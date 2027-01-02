using BeagleTerm.Utilities;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using BeagleTerm.Capabilities;
using BeagleTerm.Lifetimes;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>Executes the complete Git capability surface on the session host.</summary>
internal sealed class GitRpcHandler : CapabilityHandler
{
    internal sealed class GitRequestValidationException : ArgumentException
    {
        internal GitRequestValidationException(string message) : base(message) { }
        internal GitRequestValidationException(string message, Exception inner) : base(message, inner) { }
    }

    private const string PublicGitError = "Git command failed";
    private const string PublicWriteError = "Failed to write file";
    private const string PublicInternalError = "Git request failed";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true
    };
    internal const string NotTheUser = "Refused: only the user can do this, in the BeagleTerm window.";
    private readonly GitService _git;
    private readonly GitWorktreeOps _worktrees;
    private readonly GitHistoryPreviewService _history = new();
    private readonly GitHistoryApplyService _apply;
    private readonly GitHistoryPushService _push = new();
    private readonly GitRestorePointService _restorePoints;
    private readonly TaskWorktreeRegistry _taskWorktrees;
    private readonly HistoryDraftStore _drafts;
    /// <summary>Set by the daemon, which has the terminals they run in; null where there are none.</summary>
    internal HistoryTests.HistoryTestRuns? Tests { get; set; }
    /// <summary>The terminals of this daemon, one of which may work in a worktree that is removed; null where there are none.</summary>
    internal ProcessRpcHandler? Terminals
    {
        get => _terminals;
        set
        {
            _terminals = value;
            _worktrees.RunsAgent = id => value?.RunsAgent(id) == true;
        }
    }
    private ProcessRpcHandler? _terminals;
    /// <summary>Set by the daemon: where it is put down whose each worktree and branch is (<see cref="GitWorktreeOps.Lifetimes"/>).</summary>
    internal BeagleTerm.SessionServer.Lifetimes.LifetimeKeeper? Lifetimes { set => _worktrees.Lifetimes = value; }
    private readonly Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> _writeFile;
    private readonly Func<string, CancellationToken, Task<GitCwdAuthority?>> _authorizeCwd;

    public override string CapabilityId => CapabilityIds.Git;

    internal GitRpcHandler() : this(new GitService(), WriteContainedFile, null, true) { }

    /// <summary>The daemon's handler: task bindings persist in <paramref name="taskWorktrees"/> and history edits in <paramref name="drafts"/>. Tests use the parameterless one, which keeps them in memory and never touches the developer's data directory.</summary>
    internal GitRpcHandler(TaskWorktreeRegistry taskWorktrees, HistoryDraftStore? drafts = null)
        : this(new GitService(), WriteContainedFile, null, true, taskWorktrees, drafts) { }

    internal GitRpcHandler(GitService git) : this(git, WriteContainedFile, null, false) { }

    internal GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile)
        : this(git, writeFile, null, false) { }

    internal GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile,
        Func<string, CancellationToken, Task<string>> authorizeCwd)
        : this(git, writeFile, Lift(authorizeCwd), false) { }

    internal GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile,
        Func<string, CancellationToken, Task<GitCwdAuthority?>> authorizeCwd)
        : this(git, writeFile, authorizeCwd, false) { }

    private GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile,
        Func<string, CancellationToken, Task<GitCwdAuthority?>>? authorizeCwd, bool useProductionAuthority,
        TaskWorktreeRegistry? taskWorktrees = null, HistoryDraftStore? drafts = null)
    {
        _drafts = drafts ?? new HistoryDraftStore(null);
        _apply = new GitHistoryApplyService(_history);
        _restorePoints = new GitRestorePointService(_history);
        _taskWorktrees = taskWorktrees ?? new TaskWorktreeRegistry();
        _git = git;
        _worktrees = new GitWorktreeOps(git);
        _writeFile = writeFile;
        _authorizeCwd = useProductionAuthority
            // async, not a direct return: Task<T> is invariant, so Task<GitCwdAuthority> does not
            // convert to the nullable-returning delegate the test seam shares.
            ? async (cwd, ct) => await AuthorizeCwdDetailed(_git, cwd, ct).ConfigureAwait(false)
            : authorizeCwd ?? ((_, _) => Task.FromResult<GitCwdAuthority?>(null));
        foreach (var method in AllMethods)
            Register(method, RpcWork.Plumbing, Handle);
    }

    /// <summary>Adapts the root-only test seam: no prefix (the cwd is taken as physical) and no index knowledge.</summary>
    private static Func<string, CancellationToken, Task<GitCwdAuthority?>> Lift(
        Func<string, CancellationToken, Task<string>> authorizeCwd)
        => async (cwd, ct) =>
        {
            var root = await authorizeCwd(cwd, ct).ConfigureAwait(false);
            return root is null ? null : new GitCwdAuthority(root, null, null);
        };

    /// <summary>
    /// What <see cref="AuthorizeCwdDetailed"/> establishes about a request's <c>cwd</c>.
    /// </summary>
    /// <param name="Root">The worktree root every request runs in.</param>
    /// <param name="Prefix">
    /// <c>git rev-parse --show-prefix</c>: the cwd relative to <paramref name="Root"/>, as git
    /// sees it (physical, trailing separator, empty at the root). Null when unknown.
    /// </param>
    /// <param name="KnownPaths">
    /// Lazily lists every root-relative path the index or HEAD knows, so a path that no longer
    /// exists on disk (a deletion, a rename source) can still be told root-relative from
    /// cwd-relative. Null when unavailable.
    /// </param>
    internal sealed record GitCwdAuthority(
        string Root,
        string? Prefix,
        Func<CancellationToken, Task<IReadOnlySet<string>>>? KnownPaths);

    internal static IReadOnlyList<string> AllMethods { get; } =
    [
        GitCapabilityMethods.Version, GitCapabilityMethods.Stage, GitCapabilityMethods.Unstage,
        GitCapabilityMethods.StageHunk, GitCapabilityMethods.Commit, GitCapabilityMethods.Status,
        GitCapabilityMethods.Diff, GitCapabilityMethods.Blame, GitCapabilityMethods.StashList,
        GitCapabilityMethods.StashShow, GitCapabilityMethods.StashPush, GitCapabilityMethods.StashPop,
        GitCapabilityMethods.StashDrop, GitCapabilityMethods.StashApply, GitCapabilityMethods.Reflog,
        GitCapabilityMethods.TagList, GitCapabilityMethods.TagCreate, GitCapabilityMethods.TagDelete,
        GitCapabilityMethods.CommitDetail, GitCapabilityMethods.BisectStart, GitCapabilityMethods.BisectGood,
        GitCapabilityMethods.BisectBad, GitCapabilityMethods.BisectSkip, GitCapabilityMethods.BisectReset,
        GitCapabilityMethods.BisectStatus, GitCapabilityMethods.Push, GitCapabilityMethods.Pull,
        GitCapabilityMethods.Fetch, GitCapabilityMethods.Branches, GitCapabilityMethods.Log,
        GitCapabilityMethods.MergeState, GitCapabilityMethods.RebaseState, GitCapabilityMethods.ConflictFile,
        GitCapabilityMethods.Merge, GitCapabilityMethods.MergeAbort, GitCapabilityMethods.MergeContinue,
        GitCapabilityMethods.Rebase, GitCapabilityMethods.RebaseContinue, GitCapabilityMethods.RebaseAbort,
        GitCapabilityMethods.RebaseSkip, GitCapabilityMethods.RebaseEditTodo, GitCapabilityMethods.CherryPick,
        GitCapabilityMethods.CherryPickAbort, GitCapabilityMethods.CherryPickContinue,
        GitCapabilityMethods.ResolveFile, GitCapabilityMethods.CheckoutConflict,
        GitCapabilityMethods.DiffSinceBase, GitCapabilityMethods.ChangesSinceBase,
        GitCapabilityMethods.WorktreeList, GitCapabilityMethods.WorktreeStatus,
        GitCapabilityMethods.WorktreeAdd, GitCapabilityMethods.WorktreeRemove,
        GitCapabilityMethods.BranchCreate, GitCapabilityMethods.BranchDelete, GitCapabilityMethods.Dag,
        GitCapabilityMethods.HistoryPreview, GitCapabilityMethods.HistoryChanges, GitCapabilityMethods.HistoryTry, GitCapabilityMethods.HistoryEdit, GitCapabilityMethods.HistoryGoTo,
        GitCapabilityMethods.HistoryPropose, GitCapabilityMethods.HistorySettle, GitCapabilityMethods.HistoryRequestApply,
        GitCapabilityMethods.HistoryApply, GitCapabilityMethods.HistoryGoBack, GitCapabilityMethods.HistoryPush,
        GitCapabilityMethods.HistoryTest, GitCapabilityMethods.HistoryRequestTest, GitCapabilityMethods.HistoryTestStop, GitCapabilityMethods.HistoryTestResults,
        GitCapabilityMethods.HistoryRestorePoints, GitCapabilityMethods.HistoryForget
    ];

    internal static IReadOnlyList<string> ValidatedMethods { get; } = AllMethods;

    public override async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await _git.RunGitAsync(["--version"], BeagleTerm.Utilities.LaunchDirectory.ForChildren(), cancellationToken)
                .ConfigureAwait(false);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout);
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private async Task Handle(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;
        try
        {
            if (GitCapabilityMethods.IsTheUsers(request.Method))
            {
                client.TryDeclareWindow(request);
                if (!CallerIdentity.Of(client, request).IsWindow)
                {
                    await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, NotTheUser, new { reason = "not-window" }, ct)
                        .ConfigureAwait(false);
                    return;
                }
            }
            if (request.Method == GitCapabilityMethods.WorktreeRemove && request.GetStringParam("workerProcessId") is { Length: > 0 } worker
                && Terminals is not null && await Terminals.RefuseEndingWorkerAsync(client, request, worker, ct).ConfigureAwait(false))
                return;
            // Who proposes or asks is what the token proves, never what the request says.
            var asker = request.Method is GitCapabilityMethods.HistoryPropose or GitCapabilityMethods.HistoryRequestApply or GitCapabilityMethods.HistoryRequestTest
                && CallerIdentity.Of(client, request).ProcessId is { } process
                ? new Asker(OneLine(client.Callers?.NameOf?.Invoke(process) ?? AgentChatCallers.Of(process)?.Name, 80),
                    client.Callers?.Consent is { } consent
                        ? (title, detail) => consent.AskOnceAsync(client.Id, process,
                            request.Method == GitCapabilityMethods.HistoryRequestTest ? "test commits from" : "rewrite a branch from", title, detail, ct)
                        : null)
                : null;
            var owner = request.Method is GitCapabilityMethods.WorktreeAdd or GitCapabilityMethods.BranchCreate
                && CallerIdentity.Of(client, request).ProcessId is { } maker ? LifetimeOwner.Terminal(maker) : LifetimeOwner.User;
            var result = await Dispatch(request.Method, request.Params, asker, owner, ct).ConfigureAwait(false);
            // First, because the caller may have gone and the windows still have to know.
            if (request.Method is GitCapabilityMethods.HistoryPropose or GitCapabilityMethods.HistoryRequestApply or GitCapabilityMethods.HistoryRequestTest)
                client.Callers?.TellWindows(JsonRpcProtocol.SerializeNotification(GitCapabilityMethods.HistoryProposed, new { }));
            await client.WriteResponseAsync(request.Id, result, ct).ConfigureAwait(false);
        }
        catch (GitRequestValidationException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, ex.Message, ct)
                .ConfigureAwait(false);
        }
        catch (LifetimeNotRecordedException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, PublicInternalError, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The terminal a request comes from: its name, and how to put a question to the user there.</summary>
    private sealed record Asker(string? Name, Func<string, string, Task<UserConsent.Outcome>>? Ask);

    private async Task<object?> Dispatch(string method, JsonElement? parameters, Asker? asker, LifetimeOwner owner, CancellationToken ct)
    {
        if (method == GitCapabilityMethods.Version)
        {
            var raw = await _git.RunGitAsync(["--version"], BeagleTerm.Utilities.LaunchDirectory.ForChildren(), ct).ConfigureAwait(false);
            if (raw.ExitCode != 0) throw new InvalidOperationException(Error(raw));
            return new GitVersionResponse(raw.Stdout.Trim());
        }

        ValidateRequest(method, parameters);
        parameters = await AuthorizeParameters(method, parameters, ct).ConfigureAwait(false);

        return method switch
        {
            var m when m == GitCapabilityMethods.Stage => Basic(await _git.StageFiles(P<GitPathsRequest>(parameters).Cwd, P<GitPathsRequest>(parameters).Paths, ct)),
            var m when m == GitCapabilityMethods.Unstage => Basic(await _git.UnstageFiles(P<GitPathsRequest>(parameters).Cwd, P<GitPathsRequest>(parameters).Paths, ct)),
            var m when m == GitCapabilityMethods.StageHunk => Basic(await _git.StageHunk(P<GitPatchRequest>(parameters).Cwd, P<GitPatchRequest>(parameters).Patch, ct)),
            var m when m == GitCapabilityMethods.Commit => await Commit(parameters, ct),
            var m when m == GitCapabilityMethods.Status => await _git.GetStatus(P<GitCwdRequest>(parameters).Cwd, ct),
            var m when m == GitCapabilityMethods.Diff => await Diff(parameters, ct),
            var m when m == GitCapabilityMethods.Blame => await Blame(parameters, ct),
            var m when m == GitCapabilityMethods.Dag => await Dag(parameters, ct),
            var m when m == GitCapabilityMethods.StashList => new { entries = await _git.ListStash(P<GitCwdRequest>(parameters).Cwd, ct) },
            var m when m == GitCapabilityMethods.StashShow => await StashShow(parameters, ct),
            var m when m == GitCapabilityMethods.StashPush => await StashPush(parameters, ct),
            var m when m == GitCapabilityMethods.StashPop => await StashCommand(parameters, (p, i) => _git.PopStash(p.Cwd, i, ct), ct),
            var m when m == GitCapabilityMethods.StashDrop => await StashCommand(parameters, (p, i) => _git.DropStash(p.Cwd, i ?? 0, ct), ct),
            var m when m == GitCapabilityMethods.StashApply => await StashCommand(parameters, (p, i) => _git.ApplyStash(p.Cwd, i, ct), ct),
            var m when m == GitCapabilityMethods.Reflog => new { entries = await Count(parameters, _git.GetReflog, ct) },
            var m when m == GitCapabilityMethods.TagList => new { tags = await _git.ListTags(P<GitCwdRequest>(parameters).Cwd, ct) },
            var m when m == GitCapabilityMethods.TagCreate => await CreateTag(parameters, ct),
            var m when m == GitCapabilityMethods.TagDelete => await NameCommand(parameters, _git.DeleteTag, ct),
            var m when m == GitCapabilityMethods.CommitDetail => await CommitDetail(parameters, ct),
            var m when m == GitCapabilityMethods.BisectStart => await BisectStart(parameters, ct),
            var m when m == GitCapabilityMethods.BisectGood => await BisectAction(parameters, _git.BisectGood, ct),
            var m when m == GitCapabilityMethods.BisectBad => await BisectAction(parameters, _git.BisectBad, ct),
            var m when m == GitCapabilityMethods.BisectSkip => await BisectAction(parameters, _git.BisectSkip, ct),
            var m when m == GitCapabilityMethods.BisectReset => await BisectReset(parameters, ct),
            var m when m == GitCapabilityMethods.BisectStatus => await BisectStatus(parameters, ct),
            var m when m == GitCapabilityMethods.Push => await Push(parameters, ct),
            var m when m == GitCapabilityMethods.Pull => await Pull(parameters, ct),
            var m when m == GitCapabilityMethods.Fetch => await Fetch(parameters, ct),
            var m when m == GitCapabilityMethods.Branches => await Branches(parameters, ct),
            var m when m == GitCapabilityMethods.Log => new { commits = await Count(parameters, (d, n, token) => _git.GetLog(d, n, ct: token), ct) },
            var m when m == GitCapabilityMethods.MergeState => await MergeState(parameters, ct),
            var m when m == GitCapabilityMethods.RebaseState => await RebaseState(parameters, ct),
            var m when m == GitCapabilityMethods.HistoryPreview => await HistoryPreview(parameters, ct),
            var m when m == GitCapabilityMethods.HistoryChanges => P<GitHistoryChangesRequest>(parameters) is { Path: { } open } of
                ? await _history.OpenChangesAsync(of.Cwd, open, ct).ConfigureAwait(false)
                : await _history.ChangesAsync(P<GitHistoryChangesRequest>(parameters).Cwd, P<GitHistoryChangesRequest>(parameters).Hash!, ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryTry => await HistoryTry(P<GitHistoryTryRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryPropose => await HistoryPropose(P<GitHistoryProposeRequest>(parameters), asker?.Name, ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistorySettle => HistorySettle(P<GitHistorySettleRequest>(parameters)),
            var m when m == GitCapabilityMethods.HistoryRequestApply => await HistoryRequestApply(P<GitHistoryRequestApplyRequest>(parameters), asker, ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryEdit => HistoryEdit(P<GitHistoryEditRequest>(parameters)),
            var m when m == GitCapabilityMethods.HistoryGoTo => HistoryGoTo(P<GitHistoryGoToRequest>(parameters)),
            var m when m == GitCapabilityMethods.HistoryApply => await HistoryApply(P<GitHistoryApplyRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryPush => await HistoryPush(P<GitHistoryPushRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryTest => HistoryTest(P<GitHistoryTestRequest>(parameters), await _history.BranchHere(P<GitCwdRequest>(parameters).Cwd, ct).ConfigureAwait(false)),
            var m when m == GitCapabilityMethods.HistoryTestStop => new { stopped = Tests is not null && await Tests.StopAsync(P<GitHistoryTestStopRequest>(parameters).Cwd, P<GitHistoryTestStopRequest>(parameters).Branch).ConfigureAwait(false) },
            var m when m == GitCapabilityMethods.HistoryRequestTest => await HistoryRequestTest(P<GitHistoryRequestTestRequest>(parameters), asker, ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryTestResults => HistoryTestResults(P<GitHistoryTestResultsRequest>(parameters)),
            var m when m == GitCapabilityMethods.HistoryGoBack => await HistoryGoBack(P<GitHistoryGoBackRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryRestorePoints => await RestorePoints(P<GitCwdRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.HistoryForget => await ForgetRestorePoint(P<GitHistoryForgetRequest>(parameters), ct).ConfigureAwait(false),
            var m when m == GitCapabilityMethods.ConflictFile => await Conflict(parameters, ct),
            var m when m == GitCapabilityMethods.Merge => await Merge(parameters, ct),
            var m when m == GitCapabilityMethods.MergeAbort => await CwdBasic(parameters, _git.MergeAbort, ct),
            var m when m == GitCapabilityMethods.MergeContinue => await CwdOutput(parameters, _git.MergeContinue, ct),
            var m when m == GitCapabilityMethods.Rebase => await Rebase(parameters, ct),
            var m when m == GitCapabilityMethods.RebaseContinue => await RebaseContinue(parameters, ct),
            var m when m == GitCapabilityMethods.RebaseAbort => await CwdBasic(parameters, _git.RebaseAbort, ct),
            var m when m == GitCapabilityMethods.RebaseSkip => await CwdBasic(parameters, _git.RebaseSkip, ct),
            var m when m == GitCapabilityMethods.RebaseEditTodo => await EditTodo(parameters, ct),
            var m when m == GitCapabilityMethods.CherryPick => await RefOutput(parameters, _git.CherryPick, ct),
            var m when m == GitCapabilityMethods.CherryPickAbort => await CwdBasic(parameters, _git.CherryPickAbort, ct),
            var m when m == GitCapabilityMethods.CherryPickContinue => await CwdOutput(parameters, _git.CherryPickContinue, ct),
            var m when m == GitCapabilityMethods.ResolveFile => await ResolveFile(parameters, ct),
            var m when m == GitCapabilityMethods.CheckoutConflict => await CheckoutConflict(parameters, ct),
            var m when m == GitCapabilityMethods.DiffSinceBase => await DiffSinceBase(parameters, ct),
            var m when m == GitCapabilityMethods.ChangesSinceBase => await ChangesSinceBase(parameters, ct),
            var m when m == GitCapabilityMethods.WorktreeList => await Worktree(() => _worktrees.ListResponseAsync(P<GitCwdRequest>(parameters).Cwd, ct)),
            var m when m == GitCapabilityMethods.WorktreeStatus => await Worktree(() => { var p = P<GitWorktreePathRequest>(parameters); return _worktrees.StatusAsync(p.Cwd, p.Path, ct); }),
            var m when m == GitCapabilityMethods.WorktreeAdd => await WorktreeAdd(P<GitWorktreeAddRequest>(parameters), owner, ct),
            var m when m == GitCapabilityMethods.WorktreeRemove => await WorktreeRemove(P<GitWorktreeRemoveRequest>(parameters), ct),
            var m when m == GitCapabilityMethods.BranchCreate => await Worktree(() => { var p = P<GitBranchCreateRequest>(parameters); return _worktrees.BranchCreateAsync(p.Cwd, p.Name, p.Base, owner, ct); }),
            var m when m == GitCapabilityMethods.BranchDelete => await Worktree(() => { var p = P<GitBranchDeleteRequest>(parameters); return _worktrees.BranchDeleteAsync(p.Cwd, p.Name, p.Acknowledge, ct); }),
            _ => throw new GitRequestValidationException($"Unknown Git method: {method}")
        };
    }

    private async Task<object?> WorktreeAdd(GitWorktreeAddRequest p, LifetimeOwner owner, CancellationToken ct)
    {
        if (p.TaskId is not null && !TaskWorktreeRegistry.IsValidTaskId(p.TaskId))
            throw new GitRequestValidationException("Invalid taskId");
        var result = await Worktree(() => _worktrees.AddAsync(p.Cwd, p.Path, p.Branch, p.Base, owner, ct)).ConfigureAwait(false);
        if (p.TaskId is not null && IsSuccess(result))
        {
            // The root as the daemon resolves it (the same authority every later request is checked
            // against), not the path the caller typed.
            var authority = await _authorizeCwd(p.Path, ct).ConfigureAwait(false);
            if (authority is not null && !_taskWorktrees.Bind(p.TaskId, authority.Root))
                throw new GitRequestValidationException("Too many tasks are bound on this host");
        }
        return result;
    }

    private async Task<object?> WorktreeRemove(GitWorktreeRemoveRequest p, CancellationToken ct)
    {
        Func<Task<bool>>? endWorker = Terminals is { } terminals && p.WorkerProcessId is { Length: > 0 } worker
            ? () => terminals.EndWorkerAsync(worker, ct) : null;
        var result = await Worktree(() => _worktrees.RemoveAsync(p.Cwd, p.Cwd, p.Path, p.Acknowledge, endWorker, ct)).ConfigureAwait(false);
        if (IsSuccess(result)) _taskWorktrees.UnbindRoot(p.Path);
        return result;
    }

    private static bool IsSuccess(object? result) =>
        JsonSerializer.SerializeToElement(result, JsonOptions) is { ValueKind: JsonValueKind.Object } e
        && e.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;

    /// <summary>The worktree operations validate their own input with ArgumentException; surface it as a bad request.</summary>
    private static async Task<object?> Worktree(Func<Task<object>> run)
    {
        try { return await run().ConfigureAwait(false); }
        catch (ArgumentException ex) when (ex is not GitRequestValidationException)
        { throw new GitRequestValidationException(ex.Message, ex); }
    }

    /// <summary>
    /// The patch of one path since the base: <c>{ result: 'ok', mergeBase, path, hunks, binary, partial }</c>,
    /// <c>{ result: 'no-merge-base' }</c> or <c>{ result: 'git-failed', reason }</c>. A path that no
    /// longer differs is <c>ok</c> with no hunks. The path (and a rename's <c>oldPath</c>) must stay
    /// inside the worktree, through the same containment as every child-path capability.
    /// </summary>
    private async Task<object> DiffSinceBase(JsonElement? x, CancellationToken ct)
    {
        var p = P<GitDiffSinceBaseRequest>(x);
        var path = ContainedGitPath(p.Cwd, p.Path!, "path");
        var oldPath = p.OldPath is null ? null : ContainedGitPath(p.Cwd, p.OldPath, "oldPath");
        var r = await _git.GetDiffSinceBase(p.Cwd, p.Base, path, oldPath, ct).ConfigureAwait(false);
        if (r.Result != GitSinceBaseResult.Ok) return SinceBaseRefusal(r.Result, r.Reason);
        var files = r.Diff?.Files ?? [];
        var file = files.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.Ordinal)) ?? files.FirstOrDefault();
        return new
        {
            result = r.Result,
            mergeBase = r.MergeBase,
            path,
            oldPath = file?.OldPath,
            hunks = file?.Hunks ?? [],
            binary = file?.IsBinary ?? false,
            partial = r.Partial,
        };
    }

    /// <summary>
    /// The change inventory since the base (SPEC 3.8): <c>{ result: 'ok', mergeBase, files, untracked,
    /// totals, listed, complete }</c>, <c>{ result: 'no-merge-base' }</c> or <c>{ result: 'git-failed',
    /// reason }</c>. One reply, no cursor; <c>pathPrefix</c> narrows it to a contained subtree.
    /// </summary>
    private async Task<object> ChangesSinceBase(JsonElement? x, CancellationToken ct)
    {
        var p = P<GitChangesSinceBaseRequest>(x);
        var prefix = p.PathPrefix is null ? null : ContainedGitPath(p.Cwd, p.PathPrefix, "pathPrefix");
        var r = await _git.GetChangesSinceBase(p.Cwd, p.Base, prefix, ct).ConfigureAwait(false);
        if (r.Result != GitSinceBaseResult.Ok) return SinceBaseRefusal(r.Result, r.Reason);
        return new
        {
            result = r.Result,
            mergeBase = r.MergeBase,
            files = r.Files.Select(f => new
            {
                path = f.Path,
                oldPath = f.OldPath,
                status = f.Status,
                insertions = f.Insertions,
                deletions = f.Deletions,
                binary = f.Binary,
            }).ToArray(),
            untracked = r.Untracked,
            totals = new { files = r.Totals.Files, insertions = r.Totals.Insertions, deletions = r.Totals.Deletions, untracked = r.Totals.Untracked },
            listed = r.Listed,
            complete = r.Complete,
        };
    }

    /// <summary>A since-base read that did not produce changes. The reason is re-checked against the allowlist here, at the edge.</summary>
    private static object SinceBaseRefusal(string result, string? reason) => result == GitSinceBaseResult.NoMergeBase
        ? new { result }
        : new { result = GitSinceBaseResult.GitFailed, reason = reason is not null && GitSinceBaseFailure.All.Contains(reason) ? reason : GitSinceBaseFailure.DiffFailed };

    /// <summary>
    /// A caller's root-relative path, contained to the worktree (<see cref="ResolveContainedChild"/>:
    /// no rooted path, no escape through <c>..</c>, no link or reparse point on the way) and
    /// re-expressed the way git names it. It need not exist — a deleted file is a change.
    /// </summary>
    private static string ContainedGitPath(string cwd, string path, string name)
    {
        string full;
        try { full = ResolveContainedChild(cwd, path); }
        catch (GitRequestValidationException) { throw new GitRequestValidationException($"'{name}' must be a path inside the worktree"); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new GitRequestValidationException($"'{name}' must be a path inside the worktree"); }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var relative = Path.GetRelativePath(root, full);
        return OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative;
    }

    private static void ValidateRequest(string method, JsonElement? parameters)
    {
        _ = method switch
        {
            var m when m is GitCapabilityMethods.Stage or GitCapabilityMethods.Unstage => P<GitPathsRequest>(parameters),
            var m when m == GitCapabilityMethods.StageHunk => P<GitPatchRequest>(parameters),
            var m when m == GitCapabilityMethods.Commit => P<GitCommitRequest>(parameters),
            var m when m is GitCapabilityMethods.Status or GitCapabilityMethods.StashList
                or GitCapabilityMethods.TagList or GitCapabilityMethods.BisectGood
                or GitCapabilityMethods.BisectBad or GitCapabilityMethods.BisectSkip
                or GitCapabilityMethods.BisectReset or GitCapabilityMethods.BisectStatus
                or GitCapabilityMethods.MergeState or GitCapabilityMethods.RebaseState
                or GitCapabilityMethods.MergeAbort or GitCapabilityMethods.MergeContinue
                or GitCapabilityMethods.RebaseContinue or GitCapabilityMethods.RebaseAbort
                or GitCapabilityMethods.RebaseSkip or GitCapabilityMethods.CherryPickAbort
                or GitCapabilityMethods.CherryPickContinue => P<GitCwdRequest>(parameters),
            var m when m == GitCapabilityMethods.Diff => P<GitDiffRequest>(parameters),
            var m when m == GitCapabilityMethods.DiffSinceBase => P<GitDiffSinceBaseRequest>(parameters),
            var m when m == GitCapabilityMethods.ChangesSinceBase => P<GitChangesSinceBaseRequest>(parameters),
            var m when m == GitCapabilityMethods.WorktreeList => P<GitCwdRequest>(parameters),
            var m when m is GitCapabilityMethods.WorktreeStatus => P<GitWorktreePathRequest>(parameters),
            var m when m == GitCapabilityMethods.WorktreeAdd => P<GitWorktreeAddRequest>(parameters),
            var m when m == GitCapabilityMethods.WorktreeRemove => P<GitWorktreeRemoveRequest>(parameters),
            var m when m == GitCapabilityMethods.BranchCreate => P<GitBranchCreateRequest>(parameters),
            var m when m == GitCapabilityMethods.BranchDelete => P<GitBranchDeleteRequest>(parameters),
            var m when m == GitCapabilityMethods.Blame => P<GitBlameRequest>(parameters),
            var m when m == GitCapabilityMethods.Dag => P<GitDagRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryPreview => P<GitHistoryPreviewRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryChanges => P<GitHistoryChangesRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryTry => P<GitHistoryTryRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryPropose => P<GitHistoryProposeRequest>(parameters),
            var m when m == GitCapabilityMethods.HistorySettle => P<GitHistorySettleRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryRequestApply => P<GitHistoryRequestApplyRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryEdit => P<GitHistoryEditRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryGoTo => P<GitHistoryGoToRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryApply => P<GitHistoryApplyRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryPush => P<GitHistoryPushRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryTest => P<GitHistoryTestRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryTestStop => P<GitHistoryTestStopRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryRequestTest => P<GitHistoryRequestTestRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryTestResults => P<GitHistoryTestResultsRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryGoBack => P<GitHistoryGoBackRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryRestorePoints => P<GitCwdRequest>(parameters),
            var m when m == GitCapabilityMethods.HistoryForget => P<GitHistoryForgetRequest>(parameters),
            var m when m is GitCapabilityMethods.StashShow or GitCapabilityMethods.StashPop
                or GitCapabilityMethods.StashDrop or GitCapabilityMethods.StashApply => P<GitIndexRequest>(parameters),
            var m when m == GitCapabilityMethods.StashPush => P<GitStashPushRequest>(parameters),
            var m when m is GitCapabilityMethods.Reflog or GitCapabilityMethods.Log => P<GitCountRequest>(parameters),
            var m when m == GitCapabilityMethods.TagCreate => P<GitTagCreateRequest>(parameters),
            var m when m == GitCapabilityMethods.TagDelete => P<GitNameRequest>(parameters),
            var m when m is GitCapabilityMethods.CommitDetail or GitCapabilityMethods.CherryPick => P<GitRefRequest>(parameters),
            var m when m == GitCapabilityMethods.BisectStart => P<GitBisectStartRequest>(parameters),
            var m when m == GitCapabilityMethods.Push => P<GitPushRequest>(parameters),
            var m when m == GitCapabilityMethods.Pull => P<GitPullRequest>(parameters),
            var m when m == GitCapabilityMethods.Fetch => P<GitFetchRequest>(parameters),
            var m when m == GitCapabilityMethods.Branches => P<GitBranchesRequest>(parameters),
            var m when m == GitCapabilityMethods.ConflictFile => P<GitConflictRequest>(parameters),
            var m when m == GitCapabilityMethods.Merge => P<GitMergeRequest>(parameters),
            var m when m == GitCapabilityMethods.Rebase => P<GitRebaseRequest>(parameters),
            var m when m == GitCapabilityMethods.RebaseEditTodo => P<GitRebaseTodoRequest>(parameters),
            var m when m == GitCapabilityMethods.ResolveFile => P<GitResolveFileRequest>(parameters),
            var m when m == GitCapabilityMethods.CheckoutConflict => CheckoutRequest(parameters),
            _ => throw new GitRequestValidationException($"Unknown Git method: {method}")
        };
    }

    private static GitConflictRequest CheckoutRequest(JsonElement? parameters)
    {
        var request = P<GitConflictRequest>(parameters);
        if (request.Side is not ("--ours" or "--theirs"))
            throw new GitRequestValidationException("Side must be --ours or --theirs");
        return request;
    }

    /// <summary>
    /// The explicitly supplied session cwd is the authority boundary: callers may select any
    /// existing Git worktree on the session host. Only child host-file operations are confined
    /// to that authority; they must never follow a link/reparse point out of it.
    /// </summary>
    private async Task<JsonElement?> AuthorizeParameters(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (parameters is null) return null;
        var node = JsonNode.Parse(parameters.Value.GetRawText()) as JsonObject;
        var cwdNode = node?["cwd"];
        if (cwdNode is not null && (cwdNode is not JsonValue value || !value.TryGetValue<string>(out _)))
            throw new GitRequestValidationException("'cwd' must be a string");
        var cwd = cwdNode?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(cwd)) return parameters;

        var authority = await _authorizeCwd(cwd, ct).ConfigureAwait(false);
        if (authority is null) return parameters; // Unit-test seam; production never returns null.
        var canonical = authority.Root;

        // A task-scoped request is held to the worktree the daemon bound to that task. Checked on the
        // resolved root, so a cwd reaching another checkout through a link is refused as well.
        // worktree.add is the exception: its taskId is the binding being CREATED, not a scope.
        if (method != GitCapabilityMethods.WorktreeAdd && node!.TryGetPropertyValue("taskId", out var taskNode) && taskNode is not null)
        {
            var taskId = taskNode is JsonValue tv && tv.TryGetValue<string>(out var t) ? t : null;
            if (!TaskWorktreeRegistry.IsValidTaskId(taskId)
                || !_taskWorktrees.TryGetRoot(taskId!, out var bound)
                || !TaskWorktreeRegistry.SameRoot(bound, canonical))
                throw new GitRequestValidationException("Request is outside its task's worktree");
        }

        // The cwd is being replaced by the worktree root, so relative path arguments — which
        // the caller wrote against ITS cwd — have to be re-based first or they silently name a
        // different file. Widget panels already send the root (RepoPath), so this is a no-op for
        // them; GitMessageHandler's fallback to the session's cwd is the caller this is for.
        //
        // The origin is the cwd AS GIT SEES IT (root + --show-prefix), not Path.GetFullPath of
        // what the caller sent: GetFullPath does not resolve symlinks and git prints the physical
        // toplevel, so a cwd reaching the worktree through a link (a symlinked home, macOS /tmp,
        // a WSL mount) never shared a prefix with the root and every relative path fell through
        // unrebased — `git add -- x` in the root then staged <root>/x instead of <sub>/x.
        var origin = PhysicalOrigin(cwd, authority);
        await RebaseRelativePathsAsync(node!, origin, canonical, authority.KnownPaths, ct).ConfigureAwait(false);

        node!["cwd"] = canonical;
        return JsonSerializer.SerializeToElement(node, JsonOptions);
    }

    /// <summary>The request cwd as a physical path under the root, or its full path when no prefix is known.</summary>
    internal static string PhysicalOrigin(string requestCwd, GitCwdAuthority authority)
    {
        if (authority.Prefix is { } prefix)
        {
            var trimmed = prefix.Trim().TrimEnd('/', '\\');
            var combined = trimmed.Length == 0 ? authority.Root : Path.Combine(authority.Root, trimmed);
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { /* fall through to the caller's spelling */ }
        }
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(requestCwd)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return requestCwd; }
    }

    /// <summary>
    /// Rewrites the <c>path</c> / <c>paths</c> arguments of a request whose <c>cwd</c> is about
    /// to become <paramref name="root"/> so they still name the files the caller meant.
    /// </summary>
    /// <remarks>
    /// A relative path is resolved against the ORIGINAL cwd (git's own pathspec semantics) and
    /// re-expressed relative to the root. One deliberate exception: a string that names
    /// something root-relative but nothing cwd-relative is left alone. That is the shape
    /// <c>git status --porcelain=v2</c> produces — root-relative paths, which a panel spawned in
    /// a subdirectory used to hand back with its subdirectory as cwd. "Names something" is
    /// decided first on disk and then, for a path that no longer exists (a deletion, a rename
    /// source), against what the index or HEAD knows via <paramref name="knownPaths"/>; before
    /// that second step a deleted <c>sub/gone.txt</c> from a caller in <c>sub</c> became
    /// <c>sub/sub/gone.txt</c> and <c>git rm</c> failed with "pathspec did not match". When
    /// neither reading names anything the cwd reading wins, which is git's own rule. <c>..</c>
    /// resolving exactly to the root becomes <c>.</c> — it is inside the worktree, and it used
    /// to fall through and fail containment. Absolute paths and paths that resolve outside the
    /// root are left untouched; containment and git itself reject them downstream exactly as
    /// before.
    /// </remarks>
    /// <param name="origin">The caller's cwd as a physical path (see <see cref="PhysicalOrigin"/>).</param>
    internal static async Task RebaseRelativePathsAsync(JsonObject node, string origin, string root,
        Func<CancellationToken, Task<IReadOnlySet<string>>>? knownPaths, CancellationToken ct)
    {
        try { origin = Path.TrimEndingDirectorySeparator(Path.GetFullPath(origin)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return; } // AuthorizeCwd already vetted it; nothing sane to do here if it is unparsable

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(origin, root, comparison)) return; // widget callers: cwd IS the root

        // Declared before the first Rebase call: a local function's captures must be definitely
        // assigned at the CALL site, not merely somewhere in the enclosing body.
        IReadOnlySet<string>? known = null;

        // Key lookup is case-insensitive to match the deserializer (JsonOptions has
        // PropertyNameCaseInsensitive): a caller the DTOs accept with "Paths" must be rebased
        // too, or its request is silently authorised against the wrong file.
        var pathKey = KeyOf(node, "path");
        if (pathKey is not null && node[pathKey] is JsonValue pathValue && pathValue.TryGetValue<string>(out var single))
            node[pathKey] = await Rebase(single).ConfigureAwait(false);

        var pathsKey = KeyOf(node, "paths");
        if (pathsKey is not null && node[pathsKey] is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonValue v && v.TryGetValue<string>(out var s))
                    array[i] = await Rebase(s).ConfigureAwait(false);
            }
        }

        static string? KeyOf(JsonObject obj, string name)
        {
            foreach (var kv in obj)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Key;
            return null;
        }

        async Task<IReadOnlySet<string>> Known()
        {
            if (known is not null) return known;
            if (knownPaths is null) return known = new HashSet<string>();
            try { known = await knownPaths(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { known = new HashSet<string>(); } // unknown is "not known", never a failed request
            return known;
        }

        async Task<string> Rebase(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) return path;

            string viaCwd, viaRoot;
            try
            {
                viaCwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(origin, path)));
                viaRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, path)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            { return path; }

            if (string.Equals(viaCwd, root, comparison)) return "."; // `..` up to the root: inside

            var prefix = root + Path.DirectorySeparatorChar;
            if (!viaCwd.StartsWith(prefix, comparison)) return path; // escapes the worktree: rejected downstream

            var cwdReadingExists = File.Exists(viaCwd) || Directory.Exists(viaCwd);
            if (cwdReadingExists) return Path.GetRelativePath(root, viaCwd);

            var rootReadingExists = File.Exists(viaRoot) || Directory.Exists(viaRoot);
            if (rootReadingExists) return path; // porcelain-shaped: already root-relative

            // Neither is on disk: a deleted file or a rename source. Ask the index/HEAD.
            var cwdRel = GitRelative(root, viaCwd);
            var rootRel = viaRoot.StartsWith(prefix, comparison) ? GitRelative(root, viaRoot) : null;
            var set = await Known().ConfigureAwait(false);
            if (set.Contains(cwdRel)) return Path.GetRelativePath(root, viaCwd);
            if (rootRel is not null && set.Contains(rootRel)) return path;
            return Path.GetRelativePath(root, viaCwd); // git's own reading; it reports the miss
        }

        static string GitRelative(string root, string full)
            => Path.GetRelativePath(root, full).Replace('\\', '/');
    }

    /// <summary>Synchronous, root-only form kept for callers with no git knowledge (tests).</summary>
    internal static void RebaseRelativePaths(JsonObject node, string originalCwd, string root)
        => RebaseRelativePathsAsync(node, originalCwd, root, null, CancellationToken.None)
            .GetAwaiter().GetResult();

    /// <summary>The worktree root for <paramref name="cwd"/>; see <see cref="AuthorizeCwdDetailed"/>.</summary>
    internal static async Task<string> AuthorizeCwd(GitService git, string cwd, CancellationToken ct)
        => (await AuthorizeCwdDetailed(git, cwd, ct).ConfigureAwait(false)).Root;

    internal static async Task<GitCwdAuthority> AuthorizeCwdDetailed(GitService git, string cwd, CancellationToken ct)
    {
        string canonical;
        try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new GitRequestValidationException("'cwd' is not a valid path", ex); }

        if (!Directory.Exists(canonical))
            throw new GitRequestValidationException("'cwd' must name an existing directory");

        // One probe answers three questions: line 1 is the worktree test, line 2 the toplevel,
        // line 3 the cwd's prefix under it (empty at the root — so the split keeps empties).
        // The AUTHORITY is the worktree root, not the requesting directory: `git status
        // --porcelain=v2` reports root-relative paths, and a widget panel spawned from a
        // subdirectory feeds those straight back into stage/unstage. Running `git add -- <path>`
        // in the subdirectory then names a file that does not exist there. Canonicalizing to the
        // root keeps every path the panel ever sees relative to one directory.
        //
        // This widens containment from the requesting directory to the whole worktree: a caller
        // in /repo/sub may now name /repo/other/x. That is deliberate and consistent with the
        // threat model (the daemon runs as the connecting user, who owns the whole worktree) and
        // is pinned by GitRpcHandlerTests.ProductionAuthority_ContainmentIsTheWholeWorktree.
        var probe = await git.RunGitAsync(
                ["rev-parse", "--is-inside-work-tree", "--show-toplevel", "--show-prefix"], canonical, ct)
            .ConfigureAwait(false);
        var lines = probe.Stdout.Replace("\r", "").Split('\n');
        if (probe.ExitCode != 0 || lines.Length < 2
            || !string.Equals(lines[0].Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(lines[1]))
            throw new GitRequestValidationException("'cwd' must be inside an existing Git worktree");

        string root;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lines[1].Trim())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new GitRequestValidationException("'cwd' must be inside an existing Git worktree", ex); }
        if (!Directory.Exists(root))
            throw new GitRequestValidationException("'cwd' must be inside an existing Git worktree");

        var prefix = lines.Length >= 3 ? lines[2].Trim() : null;
        return new GitCwdAuthority(root, prefix, token => KnownPathsAsync(git, root, token));
    }

    /// <summary>
    /// Every root-relative path the index or HEAD knows, forward-slashed as git prints them.
    /// Consulted only for a path that exists under neither reading, so it costs nothing on the
    /// common path and one listing on a deletion.
    /// </summary>
    private static async Task<IReadOnlySet<string>> KnownPathsAsync(GitService git, string root, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var index = await git.RunGitAsync(["ls-files", "-z", "--full-name", "--cached"], root, ct).ConfigureAwait(false);
        if (index.ExitCode == 0) Add(index.Stdout);
        var head = await git.RunGitAsync(["ls-tree", "-r", "-z", "--name-only", "HEAD"], root, ct).ConfigureAwait(false);
        if (head.ExitCode == 0) Add(head.Stdout); // fails on an unborn branch: nothing to add
        return set;

        void Add(string zList)
        {
            foreach (var entry in zList.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                set.Add(entry);
        }
    }

    private static T P<T>(JsonElement? p) where T : class
    {
        T? value;
        try { value = p?.Deserialize<T>(JsonOptions); }
        catch (JsonException ex)
        {
            // The serializer's message names CLR types and converter internals — not an answer
            // (security requirement 3). Say which of the CALLER's fields was wrong, in the
            // caller's own words; the cause stays on the exception for the log.
            throw new GitRequestValidationException(DescribeJsonFault(ex), ex);
        }
        if (value is null)
            throw new GitRequestValidationException("Missing Git request parameters");
        Validate(value);
        return value;
    }

    /// <summary>
    /// A client-safe description of a deserialization fault: the missing required members (names
    /// the request itself uses), else the JSON path of the bad value, else nothing specific.
    /// </summary>
    internal static string DescribeJsonFault(JsonException ex)
    {
        const string marker = "missing required properties including:";
        var message = ex.Message;
        var at = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at >= 0)
        {
            var names = System.Text.RegularExpressions.Regex.Matches(message[(at + marker.Length)..], "'([A-Za-z0-9_]{1,64})'")
                .Select(m => m.Groups[1].Value).Distinct().Take(8).ToArray();
            if (names.Length > 0) return $"Missing required parameter(s): {string.Join(", ", names)}";
        }
        if (ex.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal)
            && path.Length <= 130 && path.Skip(2).All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '[' or ']'))
            return $"Invalid value for parameter '{path[2..]}'";
        return "Invalid Git request parameters";
    }

    private static void Validate(object value)
    {
        switch (value)
        {
            case GitPathsRequest p:
                Required(p.Cwd, "cwd");
                if (p.Paths is null || p.Paths.Count == 0 || p.Paths.Any(string.IsNullOrWhiteSpace))
                    throw new GitRequestValidationException("'paths' must contain at least one non-empty path");
                break;
            case GitPatchRequest p: Required(p.Cwd, "cwd"); Required(p.Patch, "patch"); break;
            case GitCommitRequest p: Required(p.Cwd, "cwd"); Required(p.Message, "message"); break;
            case GitBlameRequest p:
                Required(p.Cwd, "cwd"); Required(p.Path, "path");
                if (p.StartLine is <= 0 || p.EndLine is <= 0 || p.StartLine > p.EndLine)
                    throw new GitRequestValidationException("Line range must contain positive ordered values");
                break;
            case GitIndexRequest p:
                Required(p.Cwd, "cwd");
                if (p.Index is < 0) throw new GitRequestValidationException("'index' cannot be negative");
                break;
            case GitDagRequest p:
                Required(p.Cwd, "cwd");
                if (p.Count is < 1 or > 1000)
                    throw new GitRequestValidationException("'count' must be between 1 and 1000");
                break;
            case GitCountRequest p:
                Required(p.Cwd, "cwd");
                if (p.Count is < 1 or > 500)
                    throw new GitRequestValidationException("'count' must be between 1 and 500");
                break;
            case GitNameRequest p: Required(p.Cwd, "cwd"); Revision(p.Name, "name"); break;
            case GitTagCreateRequest p:
                Required(p.Cwd, "cwd"); Revision(p.Name, "name"); OptionalRevision(p.Hash, "hash"); break;
            case GitRefRequest p: Required(p.Cwd, "cwd"); Revision(p.Hash, "hash"); break;
            case GitBisectStartRequest p:
                Required(p.Cwd, "cwd"); Revision(p.Bad, "bad"); Revision(p.Good, "good"); break;
            case GitPushRequest p: Required(p.Cwd, "cwd"); Remote(p.Remote); OptionalBranchName(p.Branch, "branch"); break;
            case GitPullRequest p: Required(p.Cwd, "cwd"); Remote(p.Remote); OptionalBranchName(p.Branch, "branch"); break;
            case GitFetchRequest p: Required(p.Cwd, "cwd"); Remote(p.Remote); break;
            case GitMergeRequest p: Required(p.Cwd, "cwd"); Revision(p.Branch, "branch"); break;
            case GitRebaseRequest p: Required(p.Cwd, "cwd"); Revision(p.Onto, "onto"); break;
            case GitResolveFileRequest p: Required(p.Cwd, "cwd"); Required(p.Path, "path"); break;
            case GitConflictRequest p: Required(p.Cwd, "cwd"); Required(p.Path, "path"); break;
            case GitRebaseTodoRequest p:
                Required(p.Cwd, "cwd");
                if (p.Entries is null || p.Entries.Count == 0 || p.Entries.Any(e => e is null))
                    throw new GitRequestValidationException("'entries' must contain at least one rebase todo entry");
                foreach (var entry in p.Entries)
                {
                    TodoAction(entry.Action);
                    Revision(entry.Hash, "entries.hash");
                    Required(entry.Subject, "entries.subject");
                    if (entry.Subject.Any(char.IsControl))
                        throw new GitRequestValidationException("'entries.subject' must be a single line");
                }
                break;
            case GitWorktreePathRequest p: Required(p.Cwd, "cwd"); Required(p.Path, "path"); break;
            case GitWorktreeAddRequest p: Required(p.Cwd, "cwd"); Required(p.Path, "path"); Required(p.Branch, "branch"); break;
            case GitWorktreeRemoveRequest p: Required(p.Cwd, "cwd"); Required(p.Path, "path"); break;
            case GitDiffSinceBaseRequest p:
                Required(p.Cwd, "cwd"); Revision(p.Base, "base"); Required(p.Path, "path");
                if (p.OldPath is not null) Required(p.OldPath, "oldPath");
                break;
            case GitChangesSinceBaseRequest p:
                Required(p.Cwd, "cwd"); Revision(p.Base, "base");
                if (p.PathPrefix is not null) Required(p.PathPrefix, "pathPrefix");
                break;
            case GitBranchCreateRequest p: Required(p.Cwd, "cwd"); Required(p.Name, "name"); break;
            case GitBranchDeleteRequest p: Required(p.Cwd, "cwd"); Required(p.Name, "name"); break;
            case GitHistoryApplyRequest p: Required(p.Cwd, "cwd"); FullHash(p.Head, "head"); FullHash(p.OntoHash, "ontoHash"); Stack(p.Stack); break;
            case GitHistoryTestRequest p:
                Required(p.Cwd, "cwd"); FullHash(p.Head, "head"); FullHash(p.OntoHash, "ontoHash"); CommandLine(p.Command, "command");
                if (p.First is not null) CommandLine(p.First, "first");
                break;
            case GitHistoryRequestTestRequest p:
                Required(p.Cwd, "cwd"); Required(p.Proposal, "proposal"); CommandLine(p.Command, "command");
                if (p.First is not null) CommandLine(p.First, "first");
                break;
            case GitHistoryTestStopRequest p: Required(p.Cwd, "cwd"); break;
            case GitHistoryTestResultsRequest p:
                Required(p.Cwd, "cwd"); if (p.Command is not null) CommandLine(p.Command, "command");
                if (p.Trees is null || p.Trees.Count > GitHistoryPreviewService.MaxCommits) throw new GitRequestValidationException("'trees' must name the files of the commits");
                foreach (var tree in p.Trees) FullHash(tree, "trees");
                break;
            case GitHistoryGoBackRequest p: Required(p.Cwd, "cwd"); Required(p.RestorePoint, "restorePoint"); FullHash(p.Head, "head"); Stack(p.Stack); break;
            case GitHistoryPushRequest p:
                Required(p.Cwd, "cwd"); Required(p.Branch, "branch"); OptionalBranchName(p.Branch, "branch");
                Required(p.Name, "name"); FullHash(p.Head, "head"); FullHash(p.Tip, "tip");
                break;
            case GitHistoryForgetRequest p: Required(p.Cwd, "cwd"); Required(p.RestorePoint, "restorePoint"); FullHash(p.Hash, "hash"); break;
            case GitHistoryChangesRequest p:
                Required(p.Cwd, "cwd");
                if (p.Path is null) FullHash(p.Hash, "hash");
                // It only ever picks out a file that git itself reported as changed.
                else if (p.Hash is not null || p.Path is not { Length: > 0 and <= 4096 } || p.Path.Contains('\0'))
                    throw new GitRequestValidationException("give the 'hash' of a commit or the 'path' of a changed file");
                break;
            case GitHistoryEditRequest p:
                Required(p.Cwd, "cwd");
                Required(p.Name, "name");
                if (p.Name.Length > 200 || p.Name.Any(char.IsControl)) throw new GitRequestValidationException("'name' must be one short line");
                if (p.Steps is null || p.Dropped is null) throw new GitRequestValidationException("'steps' must name the commits to keep");
                PlanIsValid(p.Steps, p.Dropped, p.Messages, p.Answers, pieces: true);
                SplitsAreValid(p.Splits ?? []);
                // A path only ever picks out a file that git itself reported as changed, so it is not checked as a path.
                if (p.Uncommitted?.Count > GitHistoryPreviewService.MaxFiles
                    || p.Uncommitted?.Any(u => u?.Path is not { Length: > 0 and <= 4096 } || u.Path.Contains('\0') || !IsCommitOrPiece(u.Into)) == true
                    || p.Uncommitted?.DistinctBy(u => u.Path).Count() < p.Uncommitted?.Count)
                    throw new GitRequestValidationException("each file in 'uncommitted' needs its path, once, and the full hash of a commit");
                if (p.Uncommitted?.Any(u => u.Parts is null ? u.Diff is not null : u.Whole || u.Parts.Count == 0 || u.Parts.Any(i => i < 0)
                        || u.Diff?.Split("..") is not [var from, var to] || !IsFullHash(from) || !IsFullHash(to)) == true
                    || p.Uncommitted?.Sum(u => u.Parts?.Count ?? 0) > GitHistoryPreviewService.MaxChoices)
                    throw new GitRequestValidationException("chosen changes of a file need their places and the 'diff' they are places in");
                break;
            case GitHistoryTryRequest p:
                Required(p.Cwd, "cwd");
                PlanIsValid(p.Steps, p.Dropped ?? [], p.Messages, p.Answers);
                if (p is GitHistoryProposeRequest proposed)
                {
                    if (!IsOneLine(proposed.Title, 150)) throw new GitRequestValidationException("'title' must be one short line");
                    if (proposed.Reasons?.Count > 2 * GitHistoryPreviewService.MaxCommits
                        || proposed.Reasons?.Any(r => r is null || !IsFullHash(r.Hash) || !IsOneLine(r.Text, 500)) == true)
                        throw new GitRequestValidationException("each of the 'reasons' needs the full hash of a commit and a text of one line");
                }
                break;
            case GitHistorySettleRequest p: Required(p.Cwd, "cwd"); Required(p.Proposal, "proposal"); break;
            case GitHistoryRequestApplyRequest p: Required(p.Cwd, "cwd"); Required(p.Proposal, "proposal"); break;
            case GitCwdRequest p: Required(p.Cwd, "cwd"); break;
        }
    }

    private static bool IsOneLine(string? text, int most) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= most && !text.Any(char.IsControl);

    private static string? OneLine(string? text, int most)
    {
        text = string.Concat((text ?? "").Where(c => !char.IsControl(c))).Trim();
        return text.Length == 0 ? null : text.Length <= most ? text : text[..most];
    }

    private static bool IsFullHash(string? hash) => hash is { Length: 40 or 64 } && hash.All(char.IsAsciiHexDigitLower);

    /// <summary>A commit, or a piece of one that is split.</summary>
    private static bool IsCommitOrPiece(string? name) =>
        IsFullHash(name) || (name is not null && HistorySplit.PieceOf(name) is > 0 and <= GitHistoryPreviewService.MaxPieces + 1 and var piece
            && HistorySplit.CommitOf(name) is var commit && IsFullHash(commit) && name == $"{commit}/{piece}");

    /// <summary>A choice that names what the commit does not have is for the preview to refuse: only git knows.</summary>
    private static void SplitsAreValid(IReadOnlyList<GitHistorySplit> splits)
    {
        if (splits.Any(s => !IsFullHash(s?.Hash) || s!.Pieces is not { Count: > 0 }) || splits.DistinctBy(s => s.Hash).Count() < splits.Count)
            throw new GitRequestValidationException("each of the 'splits' needs the full hash of a commit, once, and its pieces");
        if (splits.Sum(s => (long)s.Pieces.Count) > GitHistoryPreviewService.MaxPieces)
            throw new GitRequestValidationException("the commits are split into too many pieces");
        GitHistoryChoice[] choices = [.. splits.SelectMany(s => s.Pieces).SelectMany(p => p is { Count: > 0 } ? p
            : throw new GitRequestValidationException("a piece needs at least one change"))];
        // A path only ever picks out a file of the commit's own diff, so it is not checked as a path.
        if (choices.Any(c => c?.Path is not { Length: > 0 and <= 4096 } || c.Path.Contains('\0') || c.Parts?.Count == 0 || c.Parts?.Any(i => i < 0) == true))
            throw new GitRequestValidationException("a choice needs its file, and the places of the changes when it is not all of them");
        if (choices.Sum(c => 1L + (c.Parts?.Count ?? 0)) > GitHistoryPreviewService.MaxChoices)
            throw new GitRequestValidationException("the pieces name too many changes");
    }

    private static void FullHash(string? value, string name)
    {
        if (!IsFullHash(value)) throw new GitRequestValidationException($"'{name}' must be a full commit hash");
    }

    /// <summary>Hashes only, each once: a plan never carries text that git could read as something else.</summary>
    /// <param name="steps">Null when the plan does not say which commits it keeps.</param>
    private static void PlanIsValid(IReadOnlyList<IReadOnlyList<string>>? steps, IReadOnlyList<string> dropped,
        IReadOnlyList<GitHistoryMessage>? messages, IReadOnlyList<GitHistoryAnswer>? answers, bool pieces = false)
    {
        // More than the preview handles, because the branch can lose commits after the draft was made.
        const int maxCommits = 2 * GitHistoryPreviewService.MaxCommits;
        if (steps?.Count > maxCommits || steps?.Any(s => s is not { Count: > 0 }) == true)
            throw new GitRequestValidationException("'steps' must name the commits to keep");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hash in (steps ?? []).SelectMany(s => s).Concat(dropped))
        {
            if (!(pieces ? IsCommitOrPiece(hash) : IsFullHash(hash)) || !seen.Add(hash) || seen.Count > maxCommits)
                throw new GitRequestValidationException("a commit in 'steps' or 'dropped' is not a full hash, or is there twice");
        }
        // Bounded because every version of a draft keeps its own copy.
        const int maxMessage = 64 * 1024, maxMessages = 256 * 1024;
        long length = 0;
        var reworded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages ?? [])
        {
            if (message?.Hash is null || !(steps is null ? IsFullHash(message.Hash) : seen.Contains(message.Hash)) || !reworded.Add(message.Hash))
                throw new GitRequestValidationException("a commit in 'messages' is not in 'steps' or 'dropped', or is there twice");
            Required(message.Text, "text");
            if (message.Text.Contains('\0')) throw new GitRequestValidationException("a commit message cannot contain a NUL character");
            if (message.Text.Length > maxMessage || (length += message.Text.Length) > maxMessages)
                throw new GitRequestValidationException("the commit messages are too long");
        }
        const int maxAnswers = 500, maxAnswerText = 512 * 1024;
        length = 0;
        var answered = new HashSet<(string, string?, string?, string?)>();
        if (answers?.Count > maxAnswers) throw new GitRequestValidationException("there are too many answers");
        foreach (var answer in answers ?? [])
        {
            // The path only ever picks out a conflict git itself reported, so it is not checked as a path.
            if (string.IsNullOrEmpty(answer?.Path) || answer.Path.Length > 4096 || answer.Path.Contains('\0')
                || new[] { answer.Base, answer.BelowHash, answer.CommitHash }.Any(h => h is not null && !IsFullHash(h))
                || !answered.Add((answer.Path, answer.Base, answer.BelowHash, answer.CommitHash)))
                throw new GitRequestValidationException("an answer does not name its file and texts, or is there twice");
            if (answer.Take is not (HistoryAnswer.Below or HistoryAnswer.Commit or HistoryAnswer.Written or HistoryAnswer.Ask)
                || (answer.Take == HistoryAnswer.Written) != (answer.Text is not null))
                throw new GitRequestValidationException("an answer is one of the sides, or a text");
            if (answer.Text?.Contains('\0') == true) throw new GitRequestValidationException("an answer cannot contain a NUL character");
            if ((length += answer.Text?.Length ?? 0) > maxAnswerText)
                throw new GitRequestValidationException("the answers written by hand are too long");
        }
    }

    private static void Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new GitRequestValidationException($"'{name}' must be a non-empty string");
    }
    private static void Revision(string? value, string name)
    {
        Required(value, name);
        if (value![0] == '-' || value.Any(char.IsControl))
            throw new GitRequestValidationException($"'{name}' is not a valid revision");
    }
    private static void OptionalRevision(string? value, string name)
    {
        if (value is not null) Revision(value, name);
    }
    // Push/Pull put `branch` after `--` as a refspec, so it must be a plain branch name and never a
    // refspec operator: ':' (delete/rename), a leading '+' (force), './..' (range), '://' (a URL as
    // the repository) or any ref-invalid character. Revision() is too permissive here — it only
    // rejects a leading '-' and control chars, which is right for a commit-ish but not for a refspec.
    private static void OptionalBranchName(string? value, string name)
    {
        if (value is null) return;
        Required(value, name);
        if (!IsValidBranchName(value!))
            throw new GitRequestValidationException($"'{name}' is not a valid branch name");
    }
    internal static bool IsValidBranchName(string value)
    {
        // git check-ref-format --branch: reject refspec syntax and the characters a ref name cannot hold.
        if (value.Length == 0 || value[0] == '+') return false;
        if (value.StartsWith('/') || value.EndsWith('/') || value.EndsWith('.')) return false;
        if (value.Contains("..") || value.Contains("//") || value.Contains("@{") || value.Contains('\\'))
            return false;
        foreach (var c in value)
        {
            if (char.IsControl(c) || c is ':' or ' ' or '~' or '^' or '?' or '*' or '[')
                return false;
        }
        return true;
    }
    private static void Remote(string? value)
    {
        if (value is null) return;
        if (!Regex.IsMatch(value, "^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant))
            throw new GitRequestValidationException("'remote' must be a configured remote name");
    }
    private static void TodoAction(string? value)
    {
        Required(value, "entries.action");
        if (value is not ("pick" or "reword" or "edit" or "squash" or "fixup" or "drop"))
            throw new GitRequestValidationException("'entries.action' is not supported");
    }
    private static object Basic(GitCommandResult r) => new { success = r.ExitCode == 0,
        error = r.ExitCode == 0 ? null : PublicGitError };
    private static GitCommandResponse OutputOnSuccess(GitCommandResult r) => new(r.ExitCode == 0,
        r.ExitCode == 0 ? r.Stdout : null, r.ExitCode == 0 ? null : r.PublicError ?? PublicGitError);
    private static object OutputAlways(GitCommandResult r) => new { success = r.ExitCode == 0,
        output = r.ExitCode == 0 ? r.Stdout : "", error = r.ExitCode == 0 ? null : PublicGitError };
    private static string Error(GitCommandResult _) => PublicGitError;
    private async Task<object> Commit(JsonElement? x, CancellationToken ct) { var p=P<GitCommitRequest>(x); return OutputOnSuccess(await _git.Commit(p.Cwd,p.Message,p.Amend,ct)); }
    private async Task<object> Diff(JsonElement? x,CancellationToken ct){var p=P<GitDiffRequest>(x);var r=await _git.GetDiff(p.Cwd,p.Staged,p.Path,ct);return new{files=r.Files,stats=r.Stats,truncated=r.Truncated};}
    private async Task<object> Dag(JsonElement? x, CancellationToken ct)
    {
        var p = P<GitDagRequest>(x);
        var r = await _git.GetDag(p.Cwd, p.Count, p.All, ct);
        return new { nodes = r.Nodes, edges = r.Edges, maxColumns = r.MaxColumns };
    }

    private async Task<object> Blame(JsonElement? x,CancellationToken ct){var p=P<GitBlameRequest>(x);var r=await _git.GetBlame(p.Cwd,p.Path,p.StartLine,p.EndLine,ct);return new{path=r.Path,lines=r.Lines,authors=r.Authors};}
    private async Task<object> StashShow(JsonElement? x,CancellationToken ct){var p=P<GitIndexRequest>(x);var r=await _git.ShowStash(p.Cwd,p.Index??0,ct);return new{files=r.Files,stats=r.Stats,truncated=r.Truncated};}
    private async Task<object> StashPush(JsonElement? x,CancellationToken ct){var p=P<GitStashPushRequest>(x);return Basic(await _git.PushStash(p.Cwd,p.Message,p.IncludeUntracked,ct));}
    /// <summary>Runs a stash command on the entry the caller was shown, wherever the list has moved it since.</summary>
    private async Task<object> StashCommand(JsonElement? x, Func<GitIndexRequest, int?, Task<GitCommandResult>> f, CancellationToken ct)
    {
        var p = P<GitIndexRequest>(x);
        if (string.IsNullOrEmpty(p.Hash)) return Basic(await f(p, p.Index).ConfigureAwait(false));
        var stashes = await _git.ListStash(p.Cwd, ct).ConfigureAwait(false);
        var entry = stashes.Find(s => string.Equals(s.Hash, p.Hash, StringComparison.OrdinalIgnoreCase));
        return entry is null
            ? new { success = false, error = "That stash is no longer in the list. Nothing was changed." }
            : Basic(await f(p, entry.Index).ConfigureAwait(false));
    }
    private static async Task<List<T>> Count<T>(JsonElement? x,Func<string,int,CancellationToken,Task<List<T>>> f,CancellationToken ct){var p=P<GitCountRequest>(x);return await f(p.Cwd,p.Count,ct);}
    private async Task<object> CreateTag(JsonElement? x,CancellationToken ct){var p=P<GitTagCreateRequest>(x);return Basic(await _git.CreateTag(p.Cwd,p.Name,p.Message,p.Hash,ct));}
    private static async Task<object> NameCommand(JsonElement? x,Func<string,string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitNameRequest>(x);return Basic(await f(p.Cwd,p.Name,ct));}
    private async Task<object> CommitDetail(JsonElement? x,CancellationToken ct){var p=P<GitRefRequest>(x);var (c,files)=await _git.GetCommitDetail(p.Cwd,p.Hash,ct);if(c is null)throw new GitRequestValidationException($"Commit not found: {p.Hash}");return new{c.Hash,c.ShortHash,c.Author,c.AuthorEmail,c.AuthorDate,c.Subject,c.Body,c.Parents,c.Refs,c.Tags,c.Branches,files=files.Select(f=>new{f.Path,f.Insertions,f.Deletions,f.IsBinary}).ToArray(),totalInsertions=files.Sum(f=>f.Insertions),totalDeletions=files.Sum(f=>f.Deletions),filesChanged=files.Count};}
    private async Task<object> BisectStart(JsonElement? x,CancellationToken ct){var p=P<GitBisectStartRequest>(x);var r=await _git.StartBisect(p.Cwd,p.Bad,p.Good,ct);return r.ExitCode==0?await BisectStatus(x,ct):new{error=PublicGitError};}
    private async Task<object> BisectAction(JsonElement? x,Func<string,string?,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitCwdRequest>(x);var r=await f(p.Cwd,null,ct);return r.ExitCode==0?await BisectStatus(x,ct):new{error=PublicGitError};}
    private async Task<object> BisectReset(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);return Basic(await _git.BisectReset(p.Cwd,ct));}
    private async Task<object> BisectStatus(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);return new{state=await _git.GetBisectState(p.Cwd,ct),log=await _git.GetBisectLog(p.Cwd,ct)};}
    private async Task<object> Push(JsonElement? x,CancellationToken ct){var p=P<GitPushRequest>(x);return OutputOnSuccess(await _git.Push(p.Cwd,p.Remote,p.Branch,p.SetUpstream,ct));}
    private async Task<object> Pull(JsonElement? x,CancellationToken ct){var p=P<GitPullRequest>(x);return OutputOnSuccess(await _git.Pull(p.Cwd,p.Remote,p.Branch,p.Rebase,ct));}
    private async Task<object> Fetch(JsonElement? x,CancellationToken ct){var p=P<GitFetchRequest>(x);return OutputOnSuccess(await _git.Fetch(p.Cwd,p.Remote,p.Prune,ct));}
    private async Task<object> Branches(JsonElement? x,CancellationToken ct){var p=P<GitBranchesRequest>(x);var branches=await _git.GetBranches(p.Cwd,p.All,ct);return new{branches=branches.Select(b=>new{b.Name,b.IsCurrent,b.IsRemote,b.TrackingBranch,b.LastCommitHash,b.LastCommitSubject,b.LastCommitDate,ahead=b.AheadCount,behind=b.BehindCount}).ToArray()};}
    private async Task<object> MergeState(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var s=await _git.GetMergeState(p.Cwd,ct);var r=await _git.GetRebaseState(p.Cwd,ct);return new{s.IsMerging,s.IsRebasing,s.IsCherryPicking,s.IsReverting,s.MergeHead,s.RebaseHead,s.OrigHead,s.Message,conflictedFiles=s.ConflictedFiles.Select(f=>new{f.Path,state=f.State.ToString()}).ToArray(),rebase=r is null?null:(object)new{r.IsInteractive,r.CurrentStep,r.TotalSteps,r.CurrentCommit,r.OntoCommit,r.HeadName,r.CurrentSubject,r.OntoSubject,r.OntoName,done=r.Done.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray(),todo=r.Todo.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray()}};}
    private async Task<object> Conflict(JsonElement? x,CancellationToken ct){var p=P<GitConflictRequest>(x);var content=await ReadContainedFile(p.Cwd,p.Path,ct);if(content is null||!content.Contains("<<<<<<<",StringComparison.Ordinal))throw new GitRequestValidationException($"No conflict found for: {p.Path}");var regions=GitBranchService.ParseConflictMarkers(content);return new{path=p.Path,content,regions=regions.Select(r=>new{r.StartLine,r.EndLine,ours=r.OursContent,theirs=r.TheirsContent,@base=r.BaseContent,r.OursLabel,r.TheirsLabel}).ToArray(),conflictCount=regions.Count};}
    private async Task<object> Merge(JsonElement? x,CancellationToken ct){var p=P<GitMergeRequest>(x);var r=await _git.Merge(p.Cwd,p.Branch,p.NoFf,p.Squash,ct);var state=await _git.GetMergeState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:PublicGitError,hasConflicts=state.ConflictedFiles.Count>0,conflictedFiles=state.ConflictedFiles.Select(f=>f.Path).ToArray()};}
    private async Task<object> Rebase(JsonElement? x,CancellationToken ct){var p=P<GitRebaseRequest>(x);var r=await _git.Rebase(p.Cwd,p.Onto,p.Interactive,ct);var state=await _git.GetMergeState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:r.PublicError??PublicGitError,hasConflicts=state.ConflictedFiles.Count>0};}
    private static async Task<object> CwdBasic(JsonElement? x,Func<string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitCwdRequest>(x);return Basic(await f(p.Cwd,ct));}
    private static async Task<object> CwdOutput(JsonElement? x,Func<string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitCwdRequest>(x);return OutputAlways(await f(p.Cwd,ct));}
    private static async Task<object> RefOutput(JsonElement? x,Func<string,string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitRefRequest>(x);return OutputAlways(await f(p.Cwd,p.Hash,ct));}
    private async Task<object> RebaseContinue(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var r=await _git.RebaseContinue(p.Cwd,ct);var state=await _git.GetRebaseState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:PublicGitError,rebaseComplete=state is null};}
    private async Task<object> ResolveFile(JsonElement? x,CancellationToken ct){var p=P<GitResolveFileRequest>(x);if(p.Content is not null){ResolveContainedChild(p.Cwd,p.Path);EnsureWritePathOutsideGitMetadata(p.Cwd,p.Path);var write=await _writeFile(p.Path,p.Cwd,p.Content,ct);if(!write.Success)return new {success=false,error=PublicWriteError};}return Basic(await _git.MarkResolved(p.Cwd,p.Path,ct));}
    private async Task<object> CheckoutConflict(JsonElement? x,CancellationToken ct){var p=P<GitConflictRequest>(x);if(p.Side is not ("--ours" or "--theirs"))throw new GitRequestValidationException("Side must be --ours or --theirs");return Basic(await _git.CheckoutConflict(p.Cwd,p.Path,p.Side,ct));}
    private async Task<object> EditTodo(JsonElement? x,CancellationToken ct)
    {
        var p = P<GitRebaseTodoRequest>(x);
        if (p.Expected is { } expected)
        {
            // An edit made on an older plan would put commits that are already applied back in line.
            var state = await _git.GetRebaseState(p.Cwd, ct).ConfigureAwait(false);
            if (state is null || !state.Todo.Select(e => (e.Action, e.Hash)).SequenceEqual(expected.Select(e => (e.Action, e.Hash))))
                return new { success = false, error = "The rebase has moved on since you started editing. Nothing was saved; cancel and edit the current plan." };
        }
        var content = new StringBuilder();
        foreach (var entry in p.Entries)
            content.AppendLine($"{entry.Action} {entry.Hash} {entry.Subject}");
        // In a linked worktree .git is a file naming the git directory, which is elsewhere: the write is contained in that one.
        var dotGit = Path.Combine(p.Cwd, ".git");
        var (root, gitDir) = File.Exists(dotGit) && RepoIdentityResolver.GitDirNamedBy(dotGit) is { } named ? (named, "") : (p.Cwd, ".git");
        var write = await WriteContainedFile(Path.Combine(gitDir, "rebase-merge", "git-rebase-todo"),
            root, content.ToString(), ct).ConfigureAwait(false);
        return new { success = write.Success };
    }

    private async Task<object> HistoryPreview(JsonElement? x, CancellationToken ct)
    {
        var p = P<GitHistoryPreviewRequest>(x);
        HistoryPreview? result = null;
        if (p.Proposal is not null && _drafts.ProposalById(p.Cwd, p.Proposal) is { } asked)
        {
            result = await _history.PreviewAsync(p.Cwd, asked.Summary.Onto, ct, _ => Once(asked.Plan)).ConfigureAwait(false);
            // Not on another branch than the one it was made for. Without a draft the view offers no edits.
            result = result.Branch != asked.Branch ? null
                : result with { Draft = null, Proposal = await _history.OfferAsync(p.Cwd, asked, result.Head, shown: true, ct).ConfigureAwait(false) };
        }
        if (result is null)
        {
            result = await _history.PreviewAsync(p.Cwd, p.Onto, ct, branch => _drafts.Get(p.Cwd, branch),
                // An older window could neither say that an answer was remembered nor change it.
                p.Remembers ? _drafts.Remembered : null).ConfigureAwait(false);
            // Also beside a refusal: the proposal can be for another base, where there is a result.
            if (result.Head is { } now && _drafts.Proposal(p.Cwd, result.Branch) is { } waiting
                && await _history.IsAboutAsync(p.Cwd, waiting, now, ct).ConfigureAwait(false))
                result = result with { Proposal = await _history.OfferAsync(p.Cwd, waiting, now, shown: false, ct).ConfigureAwait(false) };
            if (result is { Branch: { } branch, Head: { } head, Draft.At: 0, NoRemoteCopy: false })
                result = result with { RemoteCopy = await _push.CopyAsync(p.Cwd, branch, head, ct).ConfigureAwait(false) };
        }
        _ = Tests?.Tidy();
        // Not for a proposal: a run is about the user's own draft.
        if (p.Proposal is null && result is { ResultCommits: { } commits, OntoHash: { } ontoHash })
            Tests?.Wants(p.Cwd, result.Branch, new(ontoHash, result.Draft?.Version ?? 0), commits.Select(c => c.Tree));
        return result with { CanApply = true, CanTest = Tests is not null, Unfinished = await _apply.UnfinishedAsync(p.Cwd, ct, result.TheirHead).ConfigureAwait(false) };
    }

    /// <summary>A plan that is nobody's draft.</summary>
    private static HistoryDraft Once(HistoryPlan plan) => new(0, 1, [new HistoryVersion("Plan", plan)]);

    // Commits the plan does not name stay in their place, so without steps this is the branch as it is. Remembering an
    // answer is the user's own choice, which a plan from somebody else must not bring along.
    private static HistoryPlan PlanOf(GitHistoryTryRequest p) =>
        new(p.Steps ?? [], p.Dropped ?? [], MessagesOf(p.Messages), [.. AnswersOf(p.Answers).Select(a => a with { Remember = null })]);

    private async Task<HistoryPreview> WorkOut(GitHistoryTryRequest p, HistoryPlan plan, CancellationToken ct)
    {
        var result = await _history.PreviewAsync(p.Cwd, p.Onto, ct, _ => Once(plan)).ConfigureAwait(false);
        if (result.Refusal is null) PlanFits(p, plan, result);
        return result;
    }

    private async Task<object> HistoryTry(GitHistoryTryRequest p, CancellationToken ct) =>
        HistoryTryResult.From(await WorkOut(p, PlanOf(p), ct).ConfigureAwait(false));

    private async Task<object> HistoryPropose(GitHistoryProposeRequest p, string? by, CancellationToken ct)
    {
        var plan = PlanOf(p);
        var preview = await WorkOut(p, plan, ct).ConfigureAwait(false);
        var result = HistoryTryResult.From(preview);
        if (result.Refusal is not null) return new { result };
        if (preview.Rows.All(r => r.Outcome == HistoryRowOutcome.Same))
            throw new GitRequestValidationException("this plan leaves the branch as it is, so there is nothing to propose");
        var reasons = (p.Reasons ?? []).Select(r => new HistoryReason(r.Hash, r.Text)).ToArray();
        if (reasons.Select(r => r.Hash).Except(preview.Rows.Select(r => r.Hash)).FirstOrDefault() is { } unknown)
            throw new GitRequestValidationException($"there is a reason for {unknown}, which is not one of the branch's commits");
        // With the commits as they are now, so what the user looks at is this plan also when the branch gets another commit.
        var id = Guid.NewGuid().ToString("N");
        _drafts.Propose(p.Cwd, new HistoryProposal(
            new(id, by, p.Title.Trim(), preview.Onto!, preview.CommitCount, result.Steps!.Count, result.Conflicts!.Value, result.FileCount,
                preview.Rows.Sum(r => r.Answered.Count)),
            preview.Branch, preview.Head!, preview.OntoHash!, plan with { Steps = preview.Steps }, reasons));
        return new { proposal = id, result };
    }

    private object HistorySettle(GitHistorySettleRequest p) => DraftReply(_drafts.Settle(p.Cwd, p.Proposal, p.Take));

    /// <summary>
    /// Asks about exactly one result and applies exactly that one: for another head, base or branch than the one in the
    /// question, or once the user has settled the proposal in the view, there is no Apply.
    /// </summary>
    private async Task<object> HistoryRequestApply(GitHistoryRequestApplyRequest p, Asker? asker, CancellationToken ct)
    {
        if (asker?.Ask is not { } ask)
            throw new GitRequestValidationException("the user is asked on the terminal this comes from: call it from an agent in a BeagleTerm terminal");
        var (refusal, asked) = await Stands(p.Cwd, p.Proposal, ct).ConfigureAwait(false);
        if (asked is null) return No(refusal!);
        var (proposal, preview, result) = asked;
        if (preview.Rows.All(r => r.Outcome == HistoryRowOutcome.Same)) return No(HistoryApplyRefusal.NothingToApply);
        if (HistoryApplyQuestion.For(p.Cwd, proposal, preview, result, asker.Name, _drafts.Get(p.Cwd, preview.Branch).Plan is not null) is not { } question)
            return No(HistoryRequestRefusal.TooLongToAsk);

        if (RefusalOf(await ask(question.Title, question.Detail).ConfigureAwait(false)) is { } no) return No(no);
        if (_drafts.ProposalById(p.Cwd, p.Proposal) is null) return No(HistoryRequestRefusal.ProposalGone);

        // The user has said yes: an agent that leaves now does not take that back.
        var applied = await _apply.ApplyAsync(p.Cwd, proposal.Summary.Onto, new HistorySeen(proposal.Head, proposal.OntoHash, 0), asked.Plan,
            CancellationToken.None, result: result.Name,
            stack: [.. HistoryApplyQuestion.Along(preview).Select(b => new HistoryStackMove(b.Name, b.From))]).ConfigureAwait(false);
        if (applied.Refusal is null)
        {
            try { _drafts.Settle(p.Cwd, p.Proposal, take: false); }
            catch (Exception ex) { ServerLog.Log($"history drafts: an applied proposal could not be forgotten ({ex.GetType().Name}: {ex.Message})"); }
            _ = Tests?.Tidy(p.Cwd, applied.Branch);
        }
        return applied;

        static HistoryApplied No(string reason) => new() { Refusal = reason };
    }

    /// <summary>
    /// Asks about one command and the commits of one proposal, and runs exactly that. The user can stop it in the history view;
    /// the agent reads the results by the files of the commits (<c>git.history.testresults</c>).
    /// </summary>
    private async Task<object> HistoryRequestTest(GitHistoryRequestTestRequest p, Asker? asker, CancellationToken ct)
    {
        if (Tests is null) throw new GitRequestValidationException("this host runs no tests");
        if (asker?.Ask is not { } ask)
            throw new GitRequestValidationException("the user is asked on the terminal this comes from: call it from an agent in a BeagleTerm terminal");
        var (refusal, asked) = await Stands(p.Cwd, p.Proposal, ct).ConfigureAwait(false);
        if (asked is null) return No(refusal!);
        var (proposal, preview, result) = asked;
        if (preview.ResultCommits is not { Count: > 0 } commits) return No(HistoryApplyRefusal.NothingToApply);
        if (Tests.RunOf(p.Cwd, preview.Branch) is { Phase: not HistoryTests.HistoryTestPhase.Done }) return No(HistoryRequestRefusal.TestRunning);
        var command = new HistoryTests.HistoryTestCommand(p.Command.Trim(), p.First?.Trim());
        var tested = p.Again ? [] : Tests.Results(p.Cwd, command, commits.Select(c => c.Tree)).Where(HistoryTests.HistoryTestRuns.IsKnown).Select(r => r.Tree).ToHashSet(StringComparer.Ordinal);
        var known = commits.Count(c => tested.Contains(c.Tree));
        if (known == commits.Count) return new { started = false, branch = preview.Branch, resultCommits = commits };
        var question = HistoryApplyQuestion.ForTest(p.Cwd, proposal, preview, result, command, asker.Name, known);

        if (RefusalOf(await ask(question.Title, question.Detail).ConfigureAwait(false)) is { } no) return No(no);
        if (_drafts.ProposalById(p.Cwd, p.Proposal) is null) return No(HistoryRequestRefusal.ProposalGone);
        var started = Tests.Start(p.Cwd, preview.Branch, HistoryTests.HistoryTestDraft.Nobodys(proposal.OntoHash), command, p.Again, async (folder, stop) =>
        {
            IReadOnlyList<HistoryTestCommit>? ready = null;
            await _history.PreviewAsync(p.Cwd, proposal.Summary.Onto, asked.Plan, async (seen, now) =>
            {
                // The name does not cover the commits that stay as they are: another base can bring more of them.
                if (now.Name != result.Name || seen.Head != proposal.Head || seen.OntoHash != proposal.OntoHash || seen.Branch != proposal.Branch) throw new HistoryTests.HistoryTestChangedException();
                ready = await folder.PrepareAsync(p.Cwd, now, stop).ConfigureAwait(false);
            }, stop).ConfigureAwait(false);
            // Without a result there is no such proposal any more: the branch, its base or a setting of git changed.
            return ready ?? throw new HistoryTests.HistoryTestChangedException();
        });
        return started ? new { started, branch = preview.Branch, resultCommits = commits } : No(HistoryRequestRefusal.TestRunning);

        static object No(string reason) => new { refusal = reason };
    }

    /// <summary>A proposal that still stands, and what comes of it now.</summary>
    private sealed record Standing(HistoryProposal Proposal, HistoryPreview Preview, HistoryResult Result)
    {
        /// <summary>An unknown version is refused, and so is another branch that is on the same commit.</summary>
        public HistoryDraft Plan(string? branch) => PlanOf(Proposal, branch);

        public static HistoryDraft PlanOf(HistoryProposal proposal, string? branch) =>
            Once(proposal.Plan) is var plan && branch == proposal.Branch ? plan : plan with { Version = -1 };
    }

    private async Task<(string? Refusal, Standing? Standing)> Stands(string cwd, string id, CancellationToken ct)
    {
        if (_drafts.ProposalById(cwd, id) is not { } proposal) return (HistoryRequestRefusal.ProposalGone, null);
        HistoryResult? result = null;
        var preview = await _history.PreviewAsync(cwd, proposal.Summary.Onto, branch => Standing.PlanOf(proposal, branch), (_, now) =>
        {
            result = now;
            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        var refusal = preview.Refusal
            ?? (preview.Branch != proposal.Branch || preview.Head != proposal.Head ? HistoryApplyRefusal.BranchMoved
                : preview.OntoHash != proposal.OntoHash ? HistoryApplyRefusal.BaseMoved
                : preview.Rows.Any(r => r.Outcome == HistoryRowOutcome.Conflict) ? HistoryApplyRefusal.OpenQuestion
                : result is null ? HistoryApplyRefusal.NothingToApply : null);
        return refusal is null ? (null, new(proposal, preview, result!)) : (refusal, null);
    }

    /// <summary>Null when the user allowed it.</summary>
    private static string? RefusalOf(UserConsent.Outcome answer) => answer switch
    {
        UserConsent.Outcome.Allowed => null,
        UserConsent.Outcome.Declined => HistoryRequestRefusal.Declined,
        UserConsent.Outcome.NotAsked => HistoryRequestRefusal.CouldNotAsk,
        UserConsent.Outcome.NoWindow => HistoryRequestRefusal.NoWindow,
        _ => HistoryRequestRefusal.NoAnswer,
    };

    /// <summary>
    /// The user's draft lives through changes of the branch: it keeps a commit it does not know, and a message that
    /// does not count now. In a plan made for this one request those are mistakes, and a result would hide them.
    /// </summary>
    private static void PlanFits(GitHistoryTryRequest p, HistoryPlan plan, HistoryPreview result)
    {
        var branch = result.Rows.Select(r => r.Hash).ToHashSet(StringComparer.Ordinal);
        var named = plan.Commits.ToHashSet(StringComparer.Ordinal);
        if (p.Steps is not null && branch.Except(named).FirstOrDefault() is { } missing)
            throw new GitRequestValidationException($"commit {missing} of the branch is neither in 'steps' nor in 'dropped'");
        if (named.Concat(plan.Messages.Select(m => m.Hash)).Except(branch).FirstOrDefault() is { } unknown)
            throw new GitRequestValidationException($"{unknown} is not one of the branch's commits; read them again");
        if (plan.Messages.Select(m => m.Hash).Except(result.Steps.Select(s => s[0])).FirstOrDefault() is { } inside)
            throw new GitRequestValidationException($"the message for {inside} would not be used: give it for the first commit of a step");
    }

    private object HistoryEdit(GitHistoryEditRequest p)
    {
        var now = _drafts.Get(p.Cwd, p.Branch).Plan;
        // See GitHistoryUncommitted.
        HistoryChosen[]? chosen = p.Uncommitted is null ? null : [.. p.Uncommitted.Select(u => u.Parts is not null ? new HistoryChosen(u.Path, u.Into, u.Parts, u.Diff!)
            : u.Whole || now?.Chosen.LastOrDefault(c => c.Path == u.Path) is not { } kept ? null : kept with { Into = u.Into }).OfType<HistoryChosen>()];
        return DraftReply(_drafts.Edit(p.Cwd, p.Branch, p.Version, new HistoryVersion(p.Name,
            new HistoryPlan(p.Steps, p.Dropped, MessagesOf(p.Messages),
                p.Answers is null ? now?.Answers : AnswersOf(p.Answers),
                p.Uncommitted is null ? now?.Uncommitted
                    : [.. p.Uncommitted.Where(u => !chosen!.Any(c => c.Path == u.Path)).Select(u => new HistoryUncommitted(u.Path, u.Into))],
                p.Splits is null ? now?.Splits
                    : [.. p.Splits.Select(s => new HistorySplit(s.Hash, [.. s.Pieces.Select(piece =>
                        (IReadOnlyList<HistoryChoice>)[.. piece.Select(c => new HistoryChoice(c.Path, c.Parts))])]))],
                chosen ?? now?.Chosen))));
    }

    private static HistoryMessage[] MessagesOf(IReadOnlyList<GitHistoryMessage>? messages) =>
        [.. (messages ?? []).Select(m => new HistoryMessage(m.Hash, m.Text))];

    private static HistoryAnswer[] AnswersOf(IReadOnlyList<GitHistoryAnswer>? answers) =>
        [.. (answers ?? []).Select(a => new HistoryAnswer(a.Path, a.Base, a.BelowHash, a.CommitHash, a.Take, a.Text, a.Remember))];

    private object HistoryGoTo(GitHistoryGoToRequest p) => DraftReply(_drafts.GoTo(p.Cwd, p.Branch, p.Version, p.At));

    private async Task<object> HistoryApply(GitHistoryApplyRequest p, CancellationToken ct)
    {
        var draft = HistoryDraft.None;
        var applied = await _apply.ApplyAsync(p.Cwd, p.Onto, new HistorySeen(p.Head, p.OntoHash, p.Version, p.Remembered, p.Uncommitted),
            branch => draft = _drafts.Get(p.Cwd, branch), ct, p.Remembered is null ? null : _drafts.Remembered, stack: StackOf(p.Stack)).ConfigureAwait(false);
        // The branch has moved; a draft that could not be forgotten names commits it no longer has, and says so.
        if (applied.Refusal is null)
        {
            try
            {
                // Only what the result used: the draft can still hold answers to questions that it no longer asks.
                var answers = draft.Plan?.Answers.Where(a => a.Remember is not null && applied.Answered.Contains(a with { Text = null })).ToList();
                if (answers is { Count: > 0 })
                    _drafts.Remember(await _history.RepositoryOf(p.Cwd, CancellationToken.None).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("git does not name the repository"), answers);
            }
            catch (Exception ex)
            {
                applied = applied with { AnswersNotSaved = true };
                ServerLog.Log($"history drafts: answers could not be remembered ({ex.GetType().Name}: {ex.Message})");
            }
            try { _drafts.Forget(p.Cwd, applied.Branch, p.Version); }
            catch (Exception ex) { ServerLog.Log($"history drafts: an applied draft could not be forgotten ({ex.GetType().Name}: {ex.Message})"); }
            _ = Tests?.Tidy(p.Cwd, applied.Branch);
        }
        return applied;
    }

    private const int MaxCommandLine = 4000;
    /// <summary>As much as an environment variable of a terminal takes (<c>process.spawn</c>), which is how a command reaches cmd.exe.</summary>
    private const int MaxWindowsCommandLine = 512;

    private static void CommandLine(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxCommandLine || value.Any(char.IsControl))
            throw new GitRequestValidationException($"'{name}' must be one command line");
        if (OperatingSystem.IsWindows() && Environment.ExpandEnvironmentVariables(value).Length > MaxWindowsCommandLine)
            throw new GitRequestValidationException($"'{name}' is over {MaxWindowsCommandLine} characters; put it in a script of the repository");
    }

    private object HistoryTest(GitHistoryTestRequest p, string? branch)
    {
        if (Tests is null) throw new GitRequestValidationException("this host runs no tests");
        var command = new HistoryTests.HistoryTestCommand(p.Command.Trim(), p.First?.Trim());
        var started = Tests.Start(p.Cwd, branch, new(p.OntoHash, p.Version), command, p.Again, async (folder, ct) =>
        {
            IReadOnlyList<HistoryTestCommit>? commits = null;
            var draft = HistoryDraft.None;
            await _history.PreviewAsync(p.Cwd, p.Onto, b => draft = _drafts.Get(p.Cwd, b), async (now, result) =>
            {
                if (new HistorySeen(now.Head!, now.OntoHash!, draft.Version, now.Remembered, now.Uncommitted)
                        != new HistorySeen(p.Head, p.OntoHash, p.Version, p.Remembered, p.Uncommitted) || now.Branch != branch)
                    throw new HistoryTests.HistoryTestChangedException();
                commits = await folder.PrepareAsync(p.Cwd, result, ct).ConfigureAwait(false);
            }, ct, p.Remembered is null ? null : _drafts.Remembered).ConfigureAwait(false);
            return commits;
        });
        return new { started, run = Wire(Tests.RunOf(p.Cwd, branch)) };
    }

    private object HistoryTestResults(GitHistoryTestResultsRequest p) => new
    {
        run = Wire(Tests?.RunOf(p.Cwd, p.Branch)),
        others = (Tests?.Others(p.Cwd, p.Branch) ?? []).Select(r => new { branch = r.Branch, command = r.Command.Command }).ToArray(),
        results = (p.Command is null ? [] : Tests?.Results(p.Cwd, new(p.Command.Trim(), p.First?.Trim()), p.Trees) ?? []).Select(r => new
        {
            tree = r.Tree, outcome = r.Outcome.Outcome, cause = r.Outcome.Cause, exitCode = r.ExitCode,
            // Asked for every second, with up to 200 of these.
            tail = r.Outcome.Outcome == RunOutcome.Passed ? null : r.Tail, at = r.At, durationMs = r.DurationMs,
        }).ToArray(),
    };

    private static object? Wire(HistoryTests.HistoryTestRun? r) => r is null ? null : new
    {
        command = r.Command.Command, first = r.Command.First, phase = r.Phase.ToString().ToLowerInvariant(), total = r.Total, finished = r.Finished,
        tree = r.Tree, processId = r.ProcessId, problem = r.Problem, tail = r.Tail,
    };

    private async Task<object> HistoryGoBack(GitHistoryGoBackRequest p, CancellationToken ct) =>
        await _apply.GoBackAsync(p.Cwd, p.RestorePoint, p.Head, ct, StackOf(p.Stack)).ConfigureAwait(false);

    private static HistoryStackMove[] StackOf(IReadOnlyList<GitHistoryStackMove>? stack) => [.. (stack ?? []).Select(m => new HistoryStackMove(m.Name, m.From))];

    private const int MaxStack = 200;

    private static void Stack(IReadOnlyList<GitHistoryStackMove>? stack)
    {
        if (stack is null) return;
        if (stack.Count > MaxStack) throw new GitRequestValidationException($"'stack' has more than {MaxStack} branches");
        foreach (var move in stack)
        {
            Required(move?.Name, "stack.name");
            FullHash(move!.From, "stack.from");
        }
        if (stack.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != stack.Count)
            throw new GitRequestValidationException("'stack' names a branch twice");
    }

    private async Task<object> HistoryPush(GitHistoryPushRequest p, CancellationToken ct) =>
        await _push.PushAsync(p.Cwd, p.Branch, p.Head, p.Name, p.Tip, ct).ConfigureAwait(false);

    private async Task<object> RestorePoints(GitCwdRequest p, CancellationToken ct) =>
        await _restorePoints.ListAsync(p.Cwd, ct).ConfigureAwait(false) with { CanGoBack = true };

    private async Task<object> ForgetRestorePoint(GitHistoryForgetRequest p, CancellationToken ct) =>
        await _restorePoints.DeleteAsync(p.Cwd, p.RestorePoint, p.Hash, p.OnlyHere, ct).ConfigureAwait(false)
            ? new { success = true }
            : new { success = false, error = "Nothing was deleted: the restore point is gone or something about it has changed. Look at the list again." };

    private static object DraftReply((bool Accepted, HistoryDraft Draft) r) => new { accepted = r.Accepted, draft = r.Draft.State };

    private async Task<object> RebaseState(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var s=await _git.GetRebaseState(p.Cwd,ct);return s is null?new{active=false}: (object)new{active=true,s.IsInteractive,s.CurrentStep,s.TotalSteps,s.CurrentCommit,s.OntoCommit,s.HeadName,s.CurrentSubject,s.OntoSubject,s.OntoName,done=s.Done.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray(),todo=s.Todo.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray()};}

    internal static Task<(bool Success, string? Error)> WriteContainedFile(string path, string cwd,
        string content, CancellationToken ct)
        => WriteContainedFile(path, cwd, content, FileRpcHandler.MaxFileBytes, ct);

    /// <summary>
    /// Writes <paramref name="content"/> over an existing contained file. Bounded like every
    /// <c>file.*</c> write (<see cref="FileRpcHandler.MaxFileBytes"/>), measured in the bytes that
    /// would land: <c>git.resolveFile</c> was the one write path without the cap, and a UTF-8
    /// encoding of a frame's worth of text is up to three times its length.
    /// </summary>
    internal static async Task<(bool Success, string? Error)> WriteContainedFile(string path, string cwd,
        string content, long maxBytes, CancellationToken ct)
    {
        // Every UTF-16 unit is at least one byte; anything shorter is measured exactly.
        if (content.Length > maxBytes || Encoding.UTF8.GetByteCount(content) > maxBytes)
            return (false, PublicWriteError);
        try
        {
            var fullPath = ResolveContainedChild(cwd, path);
            // Resolve-file edits an existing conflicted worktree file. Open-only is deliberate:
            // creation before handle verification could leave an empty file outside the authority
            // if a parent directory were replaced with a link between validation and open.
            using var handle = OpenRegularFile(fullPath, FileAccess.Write);
            EnsureHandleRemainsContained(cwd, handle);
            await using var stream = new FileStream(handle, FileAccess.Write, 4096);
            stream.SetLength(0);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(content), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return (false, PublicWriteError); }
    }

    internal static string ResolveContainedChild(string cwd, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            throw new GitRequestValidationException("Child path must be a non-empty relative path");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var fullPath = Path.GetFullPath(Path.Combine(root, path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, comparison))
            throw new GitRequestValidationException("Child path escapes the trusted session cwd");

        var relative = Path.GetRelativePath(root, fullPath);
        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new GitRequestValidationException("Child path must not traverse a symbolic link or reparse point");
        }
        return fullPath;
    }

    /// <summary>
    /// Refuses a caller-supplied write path that lands in the repository's Git metadata.
    /// </summary>
    /// <remarks>
    /// <see cref="ResolveFile"/> writes caller content before staging it, so a path under
    /// <c>.git</c> would let the caller set <c>core.fsmonitor</c> (or plant a hook) and get code
    /// execution on the next git invocation. This is deliberately NOT part of
    /// <see cref="ResolveContainedChild"/>: <see cref="EditTodo"/> writes
    /// <c>.git/rebase-merge/git-rebase-todo</c> through it on purpose, from its own fixed path
    /// rather than from a request. The check therefore applies only at the request boundary.
    /// <para>
    /// Any <c>.git</c> segment, in any letter case, is metadata — git's own rule for paths. The git dir is
    /// then resolved from the worktree (<c>.git</c> directory, or the <c>gitdir:</c> pointer of a
    /// linked worktree / submodule) so a path that reaches it without a <c>.git</c> segment is
    /// refused too; this is the filesystem equivalent of <c>git rev-parse --git-dir</c>, without
    /// a subprocess on every write.
    /// </para>
    /// </remarks>
    private static void EnsureWritePathOutsideGitMetadata(string cwd, string path)
    {
        const string refusal = "Write path must not be inside the Git metadata directory";
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        // Case-insensitively on EVERY host. "The way the host's filesystem compares" was decided
        // by OS, and macOS (case-insensitive APFS/HFS+ by default) took the case-sensitive branch,
        // so `.GIT/config` reached the real git dir there. Git itself refuses `.git` in any case
        // in a path on every platform (verify_dotfile), so this is git's rule, not a new one; on
        // a case-sensitive host it costs only writes into a directory literally named `.GIT`.
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var fullPath = Path.GetFullPath(Path.Combine(root, path));

        var relative = Path.GetRelativePath(root, fullPath);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (string.Equals(segment, ".git", comparison))
                throw new GitRequestValidationException(refusal);
        }

        string? gitDir = null;
        var dotGit = Path.Combine(root, ".git");
        try
        {
            if (Directory.Exists(dotGit)) gitDir = dotGit;
            else if (File.Exists(dotGit))
            {
                foreach (var line in File.ReadLines(dotGit))
                {
                    var trimmed = line.Trim();
                    if (!trimmed.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) continue;
                    var target = trimmed["gitdir:".Length..].Trim();
                    if (target.Length == 0) break;
                    gitDir = Path.IsPathRooted(target) ? target : Path.Combine(root, target);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An unreadable marker is not proof the write is safe, but the segment check above
            // already covers the normal repository layout; do not turn this into a new failure.
            return;
        }

        if (gitDir is null) return;
        try { gitDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDir)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return; }

        if (string.Equals(fullPath, gitDir, comparison)
            || fullPath.StartsWith(gitDir + Path.DirectorySeparatorChar, comparison))
            throw new GitRequestValidationException(refusal);
    }

    internal static async Task<string?> ReadContainedFile(string cwd, string path, CancellationToken ct)
    {
        var fullPath = ResolveContainedChild(cwd, path);
        if (!File.Exists(fullPath)) return null;
        using var handle = OpenRegularFile(fullPath, FileAccess.Read);
        EnsureHandleRemainsContained(cwd, handle);
        await using var stream = new FileStream(handle, FileAccess.Read, 4096);
        // Security requirement 2: validate bounds before allocating. The conflict view is the
        // only Git path that reads a whole host file, and without this cap it was the cheap way
        // around FileRpcHandler.MaxFileBytes. The length is taken from the OPENED handle, after
        // containment, so a swap between validation and open cannot change what is measured.
        if (stream.Length > FileRpcHandler.MaxFileBytes)
            throw new GitRequestValidationException(
                $"File exceeds the {FileRpcHandler.MaxFileBytes / (1024 * 1024)} MB limit");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: false);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens an EXISTING regular file. A FIFO in the worktree (any user can <c>mkfifo</c> one, and
    /// a repository can be cloned with one checked out by a hook) made the open itself block until
    /// a writer — or reader — appeared: <c>open(2)</c> waits, synchronously, before any await, so
    /// the request's chain and a thread-pool thread stayed stuck for good. On Unix the open is
    /// non-blocking and an unseekable result (FIFO, socket) is refused; a regular file ignores
    /// <c>O_NONBLOCK</c>. Windows has no such files in a directory tree. The open itself is
    /// <see cref="RegularFileOpen"/>, shared with the agent template store.
    /// </summary>
    internal static SafeFileHandle OpenRegularFile(string fullPath, FileAccess access)
    {
        try
        {
            return access == FileAccess.Read
                ? RegularFileOpen.Open(fullPath, FileAccess.Read, FileShare.Read,
                    FileOptions.Asynchronous | FileOptions.SequentialScan)
                : RegularFileOpen.Open(fullPath, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        }
        catch (NotARegularFileException)
        {
            throw new GitRequestValidationException("Path is not a regular file");
        }
    }

    internal static void EnsureHandleRemainsContained(string cwd, SafeFileHandle handle)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var openedPath = Path.TrimEndingDirectorySeparator(GetFinalPath(handle));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!openedPath.StartsWith(root + Path.DirectorySeparatorChar, comparison))
            throw new GitRequestValidationException("Child path escapes the trusted session cwd");
    }

    /// <summary>Where an open file really is, through links and drive letters; a network path as <c>\\server\share\…</c>.</summary>
    internal static string GetFinalPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            var buffer = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0 || length >= buffer.Capacity)
                throw new IOException("Unable to resolve opened file path");
            var path = buffer.ToString();
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path[8..];
            return path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ? path[4..] : path;
        }

        if (OperatingSystem.IsMacOS()) return MacPath(handle);
        return File.ResolveLinkTarget($"/proc/self/fd/{handle.DangerousGetHandle()}", returnFinalTarget: true)?.FullName
            ?? throw new IOException("Unable to resolve opened file path");
    }

    /// <summary>
    /// <c>/dev/fd/N</c> is no link on macOS, so the kernel is asked: <c>vnode_fdinfowithpath</c>, a 24-byte <c>proc_fileinfo</c>, a
    /// 152-byte <c>vnode_info</c> and the path. Not <c>fcntl(F_GETPATH)</c>: its last argument is variadic, which P/Invoke passes in
    /// the wrong place on Apple silicon.
    /// </summary>
    private static string MacPath(SafeFileHandle handle)
    {
        const int vnodePathInfo = 2, pathAt = 24 + 152, maxPath = 1024;
        var info = new byte[pathAt + maxPath];
        if (ProcPidFdInfo(Environment.ProcessId, (int)handle.DangerousGetHandle(), vnodePathInfo, info, info.Length) != info.Length)
            throw new IOException("Unable to resolve opened file path");
        var path = info.AsSpan(pathAt);
        var end = path.IndexOf((byte)0);
        // Of a path that does not fit the kernel gives the end, which looks like a whole one: it has to lead to this very file.
        if (end > 0 && Encoding.UTF8.GetString(path[..end]) is var found
            && UnixStat.MacFile(found) == (BitConverter.ToUInt32(info, 24), BitConverter.ToUInt64(info, 32)))
            return found;
        throw new IOException("Unable to resolve opened file path");
    }

    [DllImport("libproc", EntryPoint = "proc_pidfdinfo")]
    private static extern int ProcPidFdInfo(int pid, int fd, int flavor, byte[] buffer, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder filePath,
        uint filePathLength, uint flags);
}
