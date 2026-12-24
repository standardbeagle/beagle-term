using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The user's goals (<see cref="ProjectGoalCapabilityMethods"/>): anyone may read them, a window alone changes them, and a
/// terminal, as its token proves it, may suggest one for a piece of work.
/// </summary>
internal sealed class ProjectGoalRpcHandler : CapabilityHandler
{
    internal const int MaxPiecesShown = 200;

    private readonly HostWork _host;
    private GoalStore Store => _host.Goals;

    public override string CapabilityId => CapabilityIds.ProjectGoals;

    /// <summary>The project a reference names, or the ones it could mean; wired by the daemon.</summary>
    internal Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> Find { get; init; } = _ => (null, []);

    public ProjectGoalRpcHandler(HostWork host)
    {
        _host = host;
        Read(ProjectGoalCapabilityMethods.Goals, GoalsAsync);
        Read(ProjectGoalCapabilityMethods.Records, (_, r, _) => Answer(Store.Records(r.GetStringParam("after"))));
        Read(ProjectGoalCapabilityMethods.History, (_, r, _) => Answer(Store.History(Id(r))));
        Change(ProjectGoalCapabilityMethods.Create, (_, r, _) => Answer(Store.Create(Title(r), DueOn(r))));
        Change(ProjectGoalCapabilityMethods.Edit, (_, r, _) => Answer(Edit(r)));
        Change(ProjectGoalCapabilityMethods.Delete, (_, r, _) => Answer(Store.Delete(Id(r), Revision(r))));
        Change(ProjectGoalCapabilityMethods.Restore, (_, r, _) => Answer(Store.Restore(Id(r), Revision(r))));
        Change(ProjectGoalCapabilityMethods.Link, (c, r, ct) => LinkAsync(c, r, Id(r), ct));
        Change(ProjectGoalCapabilityMethods.Unlink, (c, r, ct) => LinkAsync(c, r, null, ct));
        Change(ProjectGoalCapabilityMethods.Merge, (_, r, _) => Answer(Merge(r)));
        Change(ProjectGoalCapabilityMethods.Take, (_, r, _) => Answer(Store.Take(Id(r, "suggestion"))));
        Change(ProjectGoalCapabilityMethods.Refuse, (_, r, _) =>
        {
            Store.Refuse(Id(r, "suggestion"));
            return Answer(new GoalChange([], []));
        });
        Serve(ProjectGoalCapabilityMethods.Suggest, SuggestAsync);
    }

    // ---- who may ask, and how a refusal is said --------------------------------------------------------------------

    private void Read(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task<object?>> answer) => Serve(method, (client, request, ct) =>
    {
        client.TryDeclareWindow(request);
        return answer(client, request, ct);
    });

    /// <summary>A change of the user's own words: whatever a request claims, a connection that ever showed a terminal's token is not a window.</summary>
    private void Change(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task<object?>> change) => Serve(method, (client, request, ct) =>
    {
        client.TryDeclareWindow(request);
        if (!client.IsWindow)
            throw new GoalStore.Refusal(GoalRefusals.WindowOnly, "Only the user changes goals, in the BeagleTerm window; an agent can suggest one (bctl project suggest-goal)");
        return change(client, request, ct);
    });

    /// <param name="answer">Null: it has answered itself.</param>
    private void Serve(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task<object?>> answer) => Register(method, RpcWork.Plumbing, async (client, request, ct) =>
    {
        try
        {
            if (await answer(client, request, ct).ConfigureAwait(false) is { } result && !request.IsNotification)
                await client.WriteResponseAsync(request.Id, result, ct).ConfigureAwait(false);
        }
        catch (GoalStore.Refusal refused)
        {
            await client.ReplyErrorAsync(request, refused.Reason == GoalRefusals.NotSaved ? JsonRpcProtocol.InternalError : JsonRpcProtocol.InvalidParams,
                refused.Message, refused.Goal is { } goal ? new { reason = refused.Reason, goal } : new { reason = refused.Reason }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!request.IsNotification) await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, method, ex, ct).ConfigureAwait(false);
        }
    });

    private static Task<object?> Answer(object result) => Task.FromResult<object?>(result);

    // ---- the methods -----------------------------------------------------------------------------------------------

    private async Task<object?> GoalsAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        string? only = null;
        if (IsGiven(request, "project"))
        {
            if (await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false) is not { } entry) return null;
            only = entry.Key;
        }
        var withDeleted = request.GetParam("deleted") is { ValueKind: JsonValueKind.True };
        var held = Store.Read();
        var now = _host.Time.GetUtcNow().ToUnixTimeMilliseconds();
        var zone = _host.Zone();
        var pieces = GoalRules.PiecesByGoal(held);
        return new ProjectGoalsResponse(now, SessionServer.InstanceId, held.State, held.Text)
        {
            Goals = [.. held.Goals.Values.Where(g => withDeleted || !g.Deleted)
                .Select(g => (Goal: g, Pieces: pieces[g.Id].Where(p => only is null || p.Project == only).ToList()))
                .Where(g => only is null || g.Pieces.Count > 0)
                // What is open first, by its day; what has none comes after, and what is done last.
                .OrderBy(g => g.Goal.Deleted ? 2 : g.Goal.State == GoalStates.Open ? 0 : 1).ThenBy(g => g.Goal.DueOn ?? "9999", StringComparer.Ordinal)
                .ThenBy(g => g.Goal.Title, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Goal.Id, StringComparer.Ordinal)
                .Select(g =>
                {
                    long? over = GoalRules.Day(g.Goal.DueOn) is { } day ? LateWork.EndOf(day, zone) : null;
                    return new GoalWithPieces(g.Goal, [.. g.Pieces.Take(MaxPiecesShown)], g.Pieces.Count, over,
                        g.Goal is { State: GoalStates.Open, Deleted: false } && now >= over);
                })],
            Suggestions = [.. held.Suggestions.Select(s => s.Suggestion).Where(s => only is null || s.Project == only)],
        };
    }

    private GoalChange Edit(JsonRpcRequest request)
    {
        var title = IsGiven(request, "title") ? Title(request) : null;
        var state = IsGiven(request, "state") ? request.GetStringParam("state") : null;
        if (IsGiven(request, "state") && state is not (GoalStates.Open or GoalStates.Done)) throw Bad("A goal is open or done");
        // Null takes the day off; one that is left out stays.
        var dayGiven = request.GetParam("dueOn") is { ValueKind: not JsonValueKind.Undefined };
        var day = DueOn(request);
        return Store.Edit(Id(request), Revision(request), g => g with { Title = title ?? g.Title, State = state ?? g.State, DueOn = dayGiven ? day : g.DueOn });
    }

    private async Task<object?> LinkAsync(ServerClient client, JsonRpcRequest request, string? goal, CancellationToken ct)
    {
        var piece = Piece(request);
        if (await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false) is not { } project) return null;
        var recorded = GoalRules.RecordedBy(piece, _host.Items());
        return Store.Link(goal, project.Key, recorded, await BranchOfAsync(recorded, project, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The branch a terminal's piece stands on, where the repository has not said yet which branch is the shared one: once it does,
    /// the same work is the branch's piece. Null for any other piece.
    /// </summary>
    private async Task<string?> BranchOfAsync(string piece, ProjectEntry project, CancellationToken ct)
    {
        if (!piece.StartsWith(GoalRules.Terminal, StringComparison.Ordinal) || _host.GitHub.Peek(project.OriginUrl)?.DefaultBranch is not null) return null;
        var (_, stands, repo) = (await _host.Everywhere(ct).ConfigureAwait(false)).FirstOrDefault(t => t.Terminal.ProcessId == piece[GoalRules.Terminal.Length..]);
        return stands?.Key == project.Key && repo is { Detached: false, Branch: { Length: > 0 } branch } && GoalRules.IsPiece(GoalRules.Branch + branch) ? GoalRules.Branch + branch : null;
    }

    private GoalMergeResponse Merge(JsonRpcRequest request)
    {
        var goals = Records<Goal>(request, "goals");
        var links = Records<GoalLink>(request, "links");
        if (goals.Count + links.Count > GoalStore.MaxMerge) throw Bad($"At most {GoalStore.MaxMerge} goals and links in one call; send the rest in the next");
        var merged = Store.Merge([.. goals.Where(GoalRules.IsSound)], [.. links.Where(GoalRules.IsSound)]);
        const string unknown = "This host does not understand it; it may be a newer BeagleTerm's";
        return merged with
        {
            Refused = [.. merged.Refused,
                .. goals.Where(g => !GoalRules.IsSound(g)).Select(g => new GoalNotMerged(g.Id ?? "", GoalRefusals.BadRequest, unknown)),
                .. links.Where(l => !GoalRules.IsSound(l)).Select(l => new GoalNotMerged($"{l.Project} {l.Piece}", GoalRefusals.BadRequest, unknown))],
        };
    }

    /// <summary>
    /// From the terminal its token proves, about the piece that terminal is on unless another is named. The piece must be there now:
    /// a suggestion for work nobody can see is one the user cannot judge.
    /// </summary>
    private async Task<object?> SuggestAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (CallerIdentity.Of(client, request).ProcessId is not { } processId)
            throw new GoalStore.Refusal(GoalRefusals.NoIdentity, CallerIdentity.NoIdentity.Message);
        var goal = IsGiven(request, "goal") ? Id(request, "goal") : null;
        if (goal is not null == IsGiven(request, "title")) throw Bad("Name a goal, or give the title of a new one");
        var title = goal is null ? Title(request) : null;
        var named = IsGiven(request, "piece") ? Piece(request) : null;
        var everywhere = await _host.Everywhere(ct).ConfigureAwait(false);
        var (terminal, stands, _) = everywhere.FirstOrDefault(t => t.Terminal.ProcessId == processId);
        ProjectEntry? project;
        if (IsGiven(request, "project"))
        {
            project = await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false);
            if (project is null) return null;
        }
        else
        {
            project = _host.Projects().FirstOrDefault(p => p.Key == stands?.Key)
                ?? throw new GoalStore.Refusal(GoalRefusals.NotFound, "This terminal is in no project; name one");
        }
        var moment = await _host.NowAsync([project], ct).ConfigureAwait(false);
        var piece = moment.Pieces(moment.Projects[0]).FirstOrDefault(p => named is null ? p.Terminals.Any(t => t.ProcessId == processId) : p.Id == named)
            ?? throw new GoalStore.Refusal(GoalRefusals.NotFound, named is null ? "This terminal is on no work of that project; name the piece" : "There is no such piece of work now (project.work lists them)");
        var recorded = GoalRules.RecordedBy(piece.Id, _host.Items());
        return Store.Suggest(project.Key, recorded, GoalRules.NamesOf(piece), goal, title, piece.Goal?.Id,
            new GoalSuggester(processId, terminal?.Name, terminal?.Agent), await BranchOfAsync(recorded, project, ct).ConfigureAwait(false));
    }

    // ---- what a request says ---------------------------------------------------------------------------------------

    private static GoalStore.Refusal Bad(string text) => new(GoalRefusals.BadRequest, text);

    private static bool IsGiven(JsonRpcRequest request, string name) =>
        request.GetParam(name) is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };

    private static string Id(JsonRpcRequest request, string name = "id") =>
        request.GetStringParam(name) is { Length: > 0 and <= GoalRules.MaxIdChars } id ? id : throw Bad($"'{name}' is missing");

    private static long Revision(JsonRpcRequest request) =>
        request.GetParam("revision") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var revision) ? revision
            : throw Bad("'revision' is missing: the one the change was made to");

    private static string Title(JsonRpcRequest request) =>
        GoalRules.Title(request.GetStringParam("title")) ?? throw Bad($"A goal needs a title of one line, at most {GoalRules.MaxTitleChars} characters");

    private static string? DueOn(JsonRpcRequest request) => !IsGiven(request, "dueOn") ? null
        : request.GetStringParam("dueOn") is { } day && GoalRules.IsDay(day) ? day : throw Bad("Give the day as 2027-01-15");

    private static string Piece(JsonRpcRequest request) =>
        request.GetStringParam("piece") is { } piece && GoalRules.IsPiece(piece) ? piece : throw Bad("Name a piece of work by its id, as project.work gives it");

    private static List<T> Records<T>(JsonRpcRequest request, string name) where T : class
    {
        if (!IsGiven(request, name)) return [];
        try
        {
            if (request.GetParam(name)!.Value.Deserialize<List<T?>>() is { } all && all.All(r => r is not null)) return all!;
        }
        catch (JsonException) { /* said below */ }
        throw Bad($"'{name}' is no list of them");
    }
}
