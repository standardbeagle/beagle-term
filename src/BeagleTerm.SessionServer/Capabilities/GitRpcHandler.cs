using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Git;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>Executes the complete Git capability surface on the session host.</summary>
internal sealed class GitRpcHandler : CapabilityHandler
{
    private sealed class GitRequestValidationException : ArgumentException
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
    private readonly GitService _git;
    private readonly Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> _writeFile;
    private readonly Func<string, CancellationToken, Task<string>> _authorizeCwd;

    public override string CapabilityId => CapabilityIds.Git;

    internal GitRpcHandler() : this(new GitService(), WriteContainedFile, null, true) { }

    internal GitRpcHandler(GitService git) : this(git, WriteContainedFile, null, false) { }

    internal GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile)
        : this(git, writeFile, null, false) { }

    internal GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile,
        Func<string, CancellationToken, Task<string>> authorizeCwd)
        : this(git, writeFile, authorizeCwd, false) { }

    private GitRpcHandler(GitService git,
        Func<string, string, string, CancellationToken, Task<(bool Success, string? Error)>> writeFile,
        Func<string, CancellationToken, Task<string>>? authorizeCwd, bool useProductionAuthority)
    {
        _git = git;
        _writeFile = writeFile;
        _authorizeCwd = useProductionAuthority
            ? (cwd, ct) => AuthorizeCwd(_git, cwd, ct)
            : authorizeCwd ?? ((_, _) => Task.FromResult<string>(null!));
        foreach (var method in AllMethods)
            Register(method, Handle);
    }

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
        GitCapabilityMethods.ResolveFile, GitCapabilityMethods.CheckoutConflict
    ];

    internal static IReadOnlyList<string> ValidatedMethods { get; } = AllMethods;

    public override async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await _git.RunGitAsync(["--version"], Environment.CurrentDirectory, cancellationToken)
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
            var result = await Dispatch(request.Method, request.Params, ct).ConfigureAwait(false);
            await client.WriteResponseAsync(request.Id, result, ct).ConfigureAwait(false);
        }
        catch (GitRequestValidationException ex)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams, ex.Message, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InternalError, PublicInternalError, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task<object?> Dispatch(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (method == GitCapabilityMethods.Version)
        {
            var raw = await _git.RunGitAsync(["--version"], Environment.CurrentDirectory, ct).ConfigureAwait(false);
            if (raw.ExitCode != 0) throw new InvalidOperationException(Error(raw));
            return new GitVersionResponse(raw.Stdout.Trim());
        }

        ValidateRequest(method, parameters);
        parameters = await AuthorizeParameters(parameters, ct).ConfigureAwait(false);

        return method switch
        {
            var m when m == GitCapabilityMethods.Stage => Basic(await _git.StageFiles(P<GitPathsRequest>(parameters).Cwd, P<GitPathsRequest>(parameters).Paths, ct)),
            var m when m == GitCapabilityMethods.Unstage => Basic(await _git.UnstageFiles(P<GitPathsRequest>(parameters).Cwd, P<GitPathsRequest>(parameters).Paths, ct)),
            var m when m == GitCapabilityMethods.StageHunk => Basic(await _git.StageHunk(P<GitPatchRequest>(parameters).Cwd, P<GitPatchRequest>(parameters).Patch, ct)),
            var m when m == GitCapabilityMethods.Commit => await Commit(parameters, ct),
            var m when m == GitCapabilityMethods.Status => await _git.GetStatus(P<GitCwdRequest>(parameters).Cwd, ct),
            var m when m == GitCapabilityMethods.Diff => await Diff(parameters, ct),
            var m when m == GitCapabilityMethods.Blame => await Blame(parameters, ct),
            var m when m == GitCapabilityMethods.StashList => new { entries = await _git.ListStash(P<GitCwdRequest>(parameters).Cwd, ct) },
            var m when m == GitCapabilityMethods.StashShow => await StashShow(parameters, ct),
            var m when m == GitCapabilityMethods.StashPush => await StashPush(parameters, ct),
            var m when m == GitCapabilityMethods.StashPop => await StashCommand(parameters, (p, i) => _git.PopStash(p.Cwd, i, ct)),
            var m when m == GitCapabilityMethods.StashDrop => await StashCommand(parameters, (p, i) => _git.DropStash(p.Cwd, i ?? 0, ct)),
            var m when m == GitCapabilityMethods.StashApply => await StashCommand(parameters, (p, i) => _git.ApplyStash(p.Cwd, i, ct)),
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
            _ => throw new GitRequestValidationException($"Unknown Git method: {method}")
        };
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
            var m when m == GitCapabilityMethods.Blame => P<GitBlameRequest>(parameters),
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
    private async Task<JsonElement?> AuthorizeParameters(JsonElement? parameters, CancellationToken ct)
    {
        if (parameters is null) return null;
        var node = JsonNode.Parse(parameters.Value.GetRawText()) as JsonObject;
        var cwdNode = node?["cwd"];
        if (cwdNode is not null && (cwdNode is not JsonValue value || !value.TryGetValue<string>(out _)))
            throw new GitRequestValidationException("'cwd' must be a string");
        var cwd = cwdNode?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(cwd)) return parameters;

        var canonical = await _authorizeCwd(cwd, ct).ConfigureAwait(false);
        if (canonical is null) return parameters; // Unit-test seam; production never returns null.
        node!["cwd"] = canonical;
        return JsonSerializer.SerializeToElement(node, JsonOptions);
    }

    internal static async Task<string> AuthorizeCwd(GitService git, string cwd, CancellationToken ct)
    {
        string canonical;
        try { canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new GitRequestValidationException("'cwd' is not a valid path", ex); }

        if (!Directory.Exists(canonical))
            throw new GitRequestValidationException("'cwd' must name an existing directory");

        var probe = await git.RunGitAsync(["rev-parse", "--is-inside-work-tree"], canonical, ct)
            .ConfigureAwait(false);
        if (probe.ExitCode != 0 || !string.Equals(probe.Stdout.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            throw new GitRequestValidationException("'cwd' must be inside an existing Git worktree");
        return canonical;
    }

    private static T P<T>(JsonElement? p) where T : class
    {
        T? value;
        try { value = p?.Deserialize<T>(JsonOptions); }
        catch (JsonException ex)
        {
            throw new GitRequestValidationException(ex.Message, ex);
        }
        if (value is null)
            throw new GitRequestValidationException("Missing Git request parameters");
        Validate(value);
        return value;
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
            case GitPushRequest p: Required(p.Cwd, "cwd"); Remote(p.Remote); OptionalRevision(p.Branch, "branch"); break;
            case GitPullRequest p: Required(p.Cwd, "cwd"); Remote(p.Remote); OptionalRevision(p.Branch, "branch"); break;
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
            case GitCwdRequest p: Required(p.Cwd, "cwd"); break;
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
        r.ExitCode == 0 ? r.Stdout : null, r.ExitCode == 0 ? null : PublicGitError);
    private static object OutputAlways(GitCommandResult r) => new { success = r.ExitCode == 0,
        output = r.ExitCode == 0 ? r.Stdout : "", error = r.ExitCode == 0 ? null : PublicGitError };
    private static string Error(GitCommandResult _) => PublicGitError;
    private async Task<object> Commit(JsonElement? x, CancellationToken ct) { var p=P<GitCommitRequest>(x); return OutputOnSuccess(await _git.Commit(p.Cwd,p.Message,p.Amend,ct)); }
    private async Task<object> Diff(JsonElement? x,CancellationToken ct){var p=P<GitDiffRequest>(x);var r=await _git.GetDiff(p.Cwd,p.Staged,p.Path,ct);return new{files=r.Files,stats=r.Stats};}
    private async Task<object> Blame(JsonElement? x,CancellationToken ct){var p=P<GitBlameRequest>(x);var r=await _git.GetBlame(p.Cwd,p.Path,p.StartLine,p.EndLine,ct);return new{path=r.Path,lines=r.Lines,authors=r.Authors};}
    private async Task<object> StashShow(JsonElement? x,CancellationToken ct){var p=P<GitIndexRequest>(x);var r=await _git.ShowStash(p.Cwd,p.Index??0,ct);return new{files=r.Files,stats=r.Stats};}
    private async Task<object> StashPush(JsonElement? x,CancellationToken ct){var p=P<GitStashPushRequest>(x);return Basic(await _git.PushStash(p.Cwd,p.Message,p.IncludeUntracked,ct));}
    private async Task<object> StashCommand(JsonElement? x,Func<GitIndexRequest,int?,Task<GitCommandResult>> f){var p=P<GitIndexRequest>(x);return Basic(await f(p,p.Index));}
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
    private async Task<object> MergeState(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var s=await _git.GetMergeState(p.Cwd,ct);var r=await _git.GetRebaseState(p.Cwd,ct);return new{s.IsMerging,s.IsRebasing,s.IsCherryPicking,s.IsReverting,s.MergeHead,s.RebaseHead,s.OrigHead,s.Message,conflictedFiles=s.ConflictedFiles.Select(f=>new{f.Path,state=f.State.ToString()}).ToArray(),rebase=r is null?null:(object)new{r.IsInteractive,r.CurrentStep,r.TotalSteps,r.CurrentCommit,r.OntoCommit,r.HeadName,done=r.Done.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray(),todo=r.Todo.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray()}};}
    private async Task<object> Conflict(JsonElement? x,CancellationToken ct){var p=P<GitConflictRequest>(x);var content=await ReadContainedFile(p.Cwd,p.Path,ct);if(content is null||!content.Contains("<<<<<<<",StringComparison.Ordinal))throw new GitRequestValidationException($"No conflict found for: {p.Path}");var regions=GitBranchService.ParseConflictMarkers(content);return new{path=p.Path,content,regions=regions.Select(r=>new{r.StartLine,r.EndLine,ours=r.OursContent,theirs=r.TheirsContent,@base=r.BaseContent,r.OursLabel,r.TheirsLabel}).ToArray(),conflictCount=regions.Count};}
    private async Task<object> Merge(JsonElement? x,CancellationToken ct){var p=P<GitMergeRequest>(x);var r=await _git.Merge(p.Cwd,p.Branch,p.NoFf,p.Squash,ct);var state=await _git.GetMergeState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:PublicGitError,hasConflicts=state.ConflictedFiles.Count>0,conflictedFiles=state.ConflictedFiles.Select(f=>f.Path).ToArray()};}
    private async Task<object> Rebase(JsonElement? x,CancellationToken ct){var p=P<GitRebaseRequest>(x);var r=await _git.Rebase(p.Cwd,p.Onto,p.Interactive,ct);var state=await _git.GetMergeState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:PublicGitError,hasConflicts=state.ConflictedFiles.Count>0};}
    private static async Task<object> CwdBasic(JsonElement? x,Func<string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitCwdRequest>(x);return Basic(await f(p.Cwd,ct));}
    private static async Task<object> CwdOutput(JsonElement? x,Func<string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitCwdRequest>(x);return OutputAlways(await f(p.Cwd,ct));}
    private static async Task<object> RefOutput(JsonElement? x,Func<string,string,CancellationToken,Task<GitCommandResult>> f,CancellationToken ct){var p=P<GitRefRequest>(x);return OutputAlways(await f(p.Cwd,p.Hash,ct));}
    private async Task<object> RebaseContinue(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var r=await _git.RebaseContinue(p.Cwd,ct);var state=await _git.GetRebaseState(p.Cwd,ct);return new{success=r.ExitCode==0,output=r.ExitCode==0?r.Stdout:"",error=r.ExitCode==0?null:PublicGitError,rebaseComplete=state is null};}
    private async Task<object> ResolveFile(JsonElement? x,CancellationToken ct){var p=P<GitResolveFileRequest>(x);if(p.Content is not null){ResolveContainedChild(p.Cwd,p.Path);var write=await _writeFile(p.Path,p.Cwd,p.Content,ct);if(!write.Success)return new {success=false,error=PublicWriteError};}return Basic(await _git.MarkResolved(p.Cwd,p.Path,ct));}
    private async Task<object> CheckoutConflict(JsonElement? x,CancellationToken ct){var p=P<GitConflictRequest>(x);if(p.Side is not ("--ours" or "--theirs"))throw new GitRequestValidationException("Side must be --ours or --theirs");return Basic(await _git.CheckoutConflict(p.Cwd,p.Path,p.Side,ct));}
    private async Task<object> EditTodo(JsonElement? x,CancellationToken ct)
    {
        var p = P<GitRebaseTodoRequest>(x);
        var content = new StringBuilder();
        foreach (var entry in p.Entries)
            content.AppendLine($"{entry.Action} {entry.Hash} {entry.Subject}");
        var write = await WriteContainedFile(Path.Combine(".git", "rebase-merge", "git-rebase-todo"),
            p.Cwd, content.ToString(), ct).ConfigureAwait(false);
        return new { success = write.Success };
    }

    private async Task<object> RebaseState(JsonElement? x,CancellationToken ct){var p=P<GitCwdRequest>(x);var s=await _git.GetRebaseState(p.Cwd,ct);return s is null?new{active=false}: (object)new{active=true,s.IsInteractive,s.CurrentStep,s.TotalSteps,s.CurrentCommit,s.OntoCommit,s.HeadName,done=s.Done.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray(),todo=s.Todo.Select(e=>new{e.Action,e.Hash,e.Subject}).ToArray()};}

    internal static async Task<(bool Success, string? Error)> WriteContainedFile(string path, string cwd,
        string content, CancellationToken ct)
    {
        try
        {
            var fullPath = ResolveContainedChild(cwd, path);
            // Resolve-file edits an existing conflicted worktree file. Open-only is deliberate:
            // creation before handle verification could leave an empty file outside the authority
            // if a parent directory were replaced with a link between validation and open.
            using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Write,
                FileShare.None, FileOptions.Asynchronous);
            EnsureHandleRemainsContained(cwd, handle);
            await using var stream = new FileStream(handle, FileAccess.Write, 4096, isAsync: true);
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

    private static async Task<string?> ReadContainedFile(string cwd, string path, CancellationToken ct)
    {
        var fullPath = ResolveContainedChild(cwd, path);
        if (!File.Exists(fullPath)) return null;
        using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        EnsureHandleRemainsContained(cwd, handle);
        await using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096, leaveOpen: false);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private static void EnsureHandleRemainsContained(string cwd, SafeFileHandle handle)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var openedPath = Path.TrimEndingDirectorySeparator(GetFinalPath(handle));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!openedPath.StartsWith(root + Path.DirectorySeparatorChar, comparison))
            throw new GitRequestValidationException("Child path escapes the trusted session cwd");
    }

    private static string GetFinalPath(SafeFileHandle handle)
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

        var fdPath = OperatingSystem.IsLinux()
            ? $"/proc/self/fd/{handle.DangerousGetHandle()}"
            : $"/dev/fd/{handle.DangerousGetHandle()}";
        return File.ResolveLinkTarget(fdPath, returnFinalTarget: true)?.FullName
            ?? throw new IOException("Unable to resolve opened file path");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder filePath,
        uint filePathLength, uint flags);
}
