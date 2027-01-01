using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Lifetimes;

/// <summary>
/// <c>lifetime.show</c>, <c>lifetime.record</c> and <c>lifetime.forget</c>: whose a worktree is, for <c>bctl worktree show</c>, and for
/// what makes a worktree with its own git (<c>bctl agent-here new</c>).
///
/// <para>
/// <b>Who may do what.</b> Any authenticated client may ask. One may put a worktree on record only while its folder is not there, so nobody
/// takes over what somebody made, and the owner is the terminal its token proves, or else the user. A record goes only when its folder is gone.
/// </para>
/// </summary>
internal sealed class LifetimeRpcHandler : RpcHandlerBase
{
    internal const string ShowMethod = "lifetime.show";
    internal const string RecordMethod = "lifetime.record";
    internal const string ForgetMethod = "lifetime.forget";
    private const int MaxPath = 4096, MaxBranch = 1024;
    /// <summary>Far more than a host has worktrees, branches and terminals: what a client may add to them ends here.</summary>
    internal const int MaxRecords = 20_000;

    private readonly LifetimeKeeper _keeper;
    private readonly Func<string, bool> _runsAgent;

    /// <param name="runsAgent">Whether an agent is at work in a terminal (<see cref="LifetimeEnd.AsAskedBy"/>).</param>
    public LifetimeRpcHandler(LifetimeKeeper keeper, Func<string, bool>? runsAgent = null)
    {
        _runsAgent = runsAgent ?? (static _ => false);
        _keeper = keeper;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("lifetime.show", RpcWork.Plumbing, HandleShowAsync);
        Register("lifetime.record", RpcWork.Plumbing, HandleRecordAsync);
        Register("lifetime.forget", RpcWork.Plumbing, HandleForgetAsync);
    }

    private static Thing? WorktreeIn(JsonRpcRequest request) => FullPath(request.GetStringParam("path")) is { } path ? Thing.Worktree(path) : null;

    private static string? FullPath(string? path) =>
        path is { Length: > 0 and <= MaxPath } && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;

    private static Task ReplyBadPathAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "path is the full path of a worktree", new { reason = "bad-path" }, ct);

    private static Task ReplyUnreadAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "The records could not be read", new { reason = "unread" }, ct);

    private static LifetimeOwner OwnerAsking(ServerClient client, JsonRpcRequest request) =>
        CallerIdentity.Of(client, request).ProcessId is { } terminal ? LifetimeOwner.Terminal(terminal) : LifetimeOwner.User;

    /// <summary>Somebody else put the worktree on record just now, and is making it.</summary>
    private bool IsAnothers(Thing tree, LifetimeOwner owner) => _keeper.Store.Get(tree) is { } record && record.Owner != owner && _keeper.IsBeingMade(record);

    private static Task ReplyBeingMadeAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Somebody else is making a worktree there", new { reason = "being-made" }, ct);

    private async Task HandleShowAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WorktreeIn(request) is not { } tree) { await ReplyBadPathAsync(client, request, ct); return; }
        LifetimeRecord? record;
        IReadOnlyList<Thing> neededBy;
        try
        {
            record = _keeper.Store.Get(tree);
            neededBy = _keeper.NeededBy(tree, record);
        }
        catch (IOException) { await ReplyUnreadAsync(client, request, ct); return; }
        await client.ReplyAsync(request, new
        {
            path = tree.Name,
            exists = Directory.Exists(tree.Name),
            record = record is null ? null : new
            {
                owner = new { kind = OwnerWord(record.Owner.Kind), id = record.Owner.Id },
                end = new { kind = EndWord(record.End.Kind), at = record.End.At, why = record.End.Why },
                made = record.Made,
                needs = record.Needs.Select(Wire),
                with = record.With.Select(Wire),
            },
            neededBy = neededBy.Select(Wire),
        }, ct);
    }

    private static object Wire(Thing thing) => new { kind = thing.Kind.ToString().ToLowerInvariant(), name = thing.Name };

    private static string OwnerWord(OwnerKind kind) => kind switch
    {
        OwnerKind.BacklogItem => "backlog-item",
        OwnerKind.Terminal => "terminal",
        OwnerKind.Session => "session",
        OwnerKind.Server => "server",
        _ => "user",
    };

    private static string EndWord(EndKind kind) => kind switch
    {
        EndKind.Merged => "merged",
        EndKind.WithOwner => "with-owner",
        EndKind.AtTime => "at-time",
        _ => "outlives",
    };

    private async Task HandleRecordAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WorktreeIn(request) is not { } tree || FullPath(request.GetStringParam("repository")) is not { } folder)
        {
            await ReplyBadPathAsync(client, request, ct);
            return;
        }
        if (request.GetStringParam("branch") is not { Length: > 0 and <= MaxBranch } name || name.Any(char.IsControl) || name.StartsWith('-'))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "branch is the name of the branch it is for", new { reason = "bad-branch" }, ct);
            return;
        }
        if (Path.Exists(tree.Name))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That folder is there already", new { reason = "exists" }, ct);
            return;
        }
        // Without it nobody could tell later whether the worktree is gone or its disk is not mounted.
        if (!Directory.Exists(Path.GetDirectoryName(tree.Name)))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "The folder it is to be made in is not there", new { reason = "no-parent" }, ct);
            return;
        }
        if (!Directory.Exists(folder) || await RepositoryGit.CommonAsync(folder, ct).ConfigureAwait(false) is not { } repository)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "repository is a folder in a git repository", new { reason = "no-repository" }, ct);
            return;
        }
        var owner = OwnerAsking(client, request);
        var end = LifetimeEnd.AsAskedBy(owner is { Kind: OwnerKind.Terminal, Id: { } id } && _runsAgent(id));
        var branch = Thing.Branch(repository, name);
        try
        {
            if (IsAnothers(tree, owner)) { await ReplyBeingMadeAsync(client, request, ct); return; }
            if (_keeper.Store.List().Count >= MaxRecords)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Too many things are on record on this host", new { reason = "too-many" }, ct);
                return;
            }
            var (tip, told) = await RepositoryGit.CommitAsync(repository, "refs/heads/" + name, ct).ConfigureAwait(false);
            // A branch that is there is somebody's already.
            if (told && tip is null) _keeper.Store.Write(branch, owner, end);
            _keeper.Store.Write(tree, owner, end, with: [branch]);
        }
        catch (IOException ex)
        {
            RpcErrorScrub.LogFault("lifetime.record", ex);
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "The record could not be written, so nothing may be made", new { reason = "not-recorded" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { recorded = true }, ct);
    }

    private async Task HandleForgetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (WorktreeIn(request) is not { } tree) { await ReplyBadPathAsync(client, request, ct); return; }
        if (Path.Exists(tree.Name))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "That folder is still there", new { reason = "exists" }, ct);
            return;
        }
        try
        {
            if (IsAnothers(tree, OwnerAsking(client, request))) { await ReplyBeingMadeAsync(client, request, ct); return; }
        }
        catch (IOException) { await ReplyUnreadAsync(client, request, ct); return; }
        // Its branch may be there still; the record of one that is not goes with the next sweep.
        _keeper.Store.Forget(tree);
        await client.ReplyAsync(request, new { forgotten = true }, ct);
    }
}
