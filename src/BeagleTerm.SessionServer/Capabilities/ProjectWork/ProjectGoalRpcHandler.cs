using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Projects;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The user's goals (<see cref="ProjectGoalCapabilityMethods"/>): anyone may read them, the user's own window alone changes them, and a
/// terminal, as its token proves it, may suggest one for a piece of work.
/// </summary>
internal sealed class ProjectGoalRpcHandler : CapabilityHandler
{
    internal const int MaxPiecesShown = 200;
    /// <summary>One change replaces at most two corrections of a part.</summary>
    private const int MaxAgain = 10;
    /// <summary>
    /// Work can look gone for a while: git or GitHub did not answer, a rebase is under way, a deleted goal is restored. So a suggestion
    /// for it goes only when it is older than this, too.
    /// </summary>
    internal const long GoneAfterMs = 30L * 24 * 60 * 60 * 1000;

    private readonly HostWork _host;
    /// <summary>The user's changes that have begun and may still wait for git or GitHub, whatever connection they came on.</summary>
    private readonly ConcurrentDictionary<Task, byte> _underWay = new();
    private GoalStore Store => _host.Goals;

    public override string CapabilityId => CapabilityIds.ProjectGoals;

    /// <summary>The project a reference names, or the ones it could mean; wired by the daemon.</summary>
    internal Func<string, (ProjectEntry? Entry, IReadOnlyList<ProjectEntry> Ambiguous)> Find { get; init; } = _ => (null, []);

    public ProjectGoalRpcHandler(HostWork host)
    {
        _host = host;
        Read(ProjectGoalCapabilityMethods.Goals, GoalsAsync);
        Read(ProjectGoalCapabilityMethods.Records, (_, r, _) => Answer(Store.Records(r.GetStringParam("after"))));
        Read(ProjectGoalCapabilityMethods.History, (_, r, _) => Answer(IsGiven(r, "id") ? Store.History(Id(r)) : Store.History(ProjectKey(r), Piece(r))));
        Change(ProjectGoalCapabilityMethods.Create, (_, r, _) => Answer(Store.Create(Title(r), DueOn(r))));
        Change(ProjectGoalCapabilityMethods.Edit, (_, r, _) => Answer(Edit(r)));
        Change(ProjectGoalCapabilityMethods.Delete, (_, r, _) => Answer(Store.Delete(Id(r), Revision(r))));
        Change(ProjectGoalCapabilityMethods.Restore, (_, r, _) => Answer(Store.Restore(Id(r), Revision(r))));
        Change(ProjectGoalCapabilityMethods.Link, (c, r, ct) => LinkAsync(c, r, Id(r), ct));
        Change(ProjectGoalCapabilityMethods.Unlink, (c, r, ct) => LinkAsync(c, r, null, ct));
        Change(ProjectGoalCapabilityMethods.Merge, async (_, r, ct) =>
        {
            // An empty one asks that what was asked before is done (GoalCarrier). The connection keeps its own order, but a change may have
            // come on one that is gone since, and it is still made.
            if (Sent(r, "goals").Count + Sent(r, "links").Count == 0) await Task.WhenAll(_underWay.Keys).WaitAsync(ct).ConfigureAwait(false);
            return Merge(r);
        });
        Change(ProjectGoalCapabilityMethods.Take, (_, r, ct) => TakeAsync(Id(r, "suggestion"), Seen(r), ct));
        Change(ProjectGoalCapabilityMethods.Refuse, (_, r, _) =>
        {
            Store.Refuse(Id(r, "suggestion"));
            return Answer(new GoalChange([], []));
        });
        Change(ProjectGoalCapabilityMethods.Correct, CorrectAsync);
        Serve(ProjectGoalCapabilityMethods.Suggest, SuggestAsync);
    }

    // ---- who may ask, and how a refusal is said --------------------------------------------------------------------

    private void Read(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task<object?>> answer) => Serve(method, (client, request, ct) =>
    {
        client.TryDeclareWindow(request);
        CallerIdentity.Of(client, request);
        return answer(client, request, ct);
    });

    /// <summary>
    /// A change of the user's own words, so from the window on their computer: not from a phone, and whatever a request claims, not from
    /// a connection that ever showed a terminal's token. That window is the local one to the daemon of every host it is connected to, so
    /// it carries the change to them.
    /// </summary>
    private void Change(string method, Func<ServerClient, JsonRpcRequest, CancellationToken, Task<object?>> change) => Serve(method, async (client, request, ct) =>
    {
        client.TryDeclareWindow(request);
        if (!CallerIdentity.Of(client, request).IsLocalWindow)
            throw new GoalStore.Refusal(GoalRefusals.WindowOnly, "Only the user changes goals and what belongs to a piece of work, in the BeagleTerm window on their computer; an agent can suggest one (bctl project suggest-goal)");
        // A merge waits for the others, so none waits for a merge.
        if (method == ProjectGoalCapabilityMethods.Merge) return await change(client, request, ct).ConfigureAwait(false);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _underWay.TryAdd(done.Task, 0);
        try { return await change(client, request, ct).ConfigureAwait(false); }
        finally
        {
            _underWay.TryRemove(done.Task, out _);
            done.SetResult();
        }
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
            var data = new Dictionary<string, object> { ["reason"] = refused.Reason };
            if (refused.Goal is { } goal) data["goal"] = goal;
            if (refused.Link is { } link) data["link"] = link;
            await client.ReplyErrorAsync(request, refused.Reason is GoalRefusals.NotSaved or GoalRefusals.NotRead ? JsonRpcProtocol.InternalError : JsonRpcProtocol.InvalidParams,
                refused.Message, data, ct).ConfigureAwait(false);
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
        // Many writers leave out what is null, so a day that is not named may be one that was to be taken off.
        if (request.GetParam("dueOn") is not { ValueKind: not JsonValueKind.Undefined }) throw Bad("'dueOn' is missing: the goal's day as it is to be, or null for none");
        var day = DueOn(request);
        return Store.Edit(Id(request), Revision(request), g => g with { Title = title ?? g.Title, State = state ?? g.State, DueOn = day });
    }

    private async Task<object?> LinkAsync(ServerClient client, JsonRpcRequest request, string? goal, CancellationToken ct)
    {
        var piece = Piece(request);
        var seen = Seen(request);
        if (await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false) is not { } project) return null;
        var recorded = GoalRules.RecordedBy(piece, _host.Items());
        return Store.Link(goal, project.Key, recorded, await BranchOfAsync(recorded, project, ct).ConfigureAwait(false), await PlacesAsync(project.Key, ct).ConfigureAwait(false), seen);
    }

    /// <summary>
    /// The user's word on whether something belongs to a piece, as the pieces are now. Taking away what is there only by their own
    /// word takes that word back, so that a proof elsewhere holds again; taking back needs neither the part nor the piece to be there.
    /// </summary>
    private async Task<object?> CorrectAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var piece = Piece(request);
        if (request.GetStringParam("part") is not { } part || !GoalRules.IsPart(part)) throw Bad("Name what belongs to the work: pr:, item:, terminal: or task: and its id");
        bool? belongs = request.GetParam("belongs") switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.Null } => null,
            _ => throw Bad("'belongs' is missing: true, false, or null to take a correction back"),
        };
        var seen = request.GetParam("seen") switch
        {
            { ValueKind: JsonValueKind.String } version => version.GetString(),
            { ValueKind: JsonValueKind.Null } => null,
            _ => throw Bad("'seen' is missing: the version of the correction that was shown, or null where there was none"),
        };
        if (await ProjectWorkRpcHandler.NamedAsync(client, request, Find, ct).ConfigureAwait(false) is not { } project) return null;
        var items = _host.Items();
        var (partAs, pieceAs) = (GoalRules.RecordedBy(part, items), GoalRules.RecordedBy(piece, items));
        var again = Again(request, project.Key, partAs);
        if (again is { Count: > 0 } && belongs is not null) throw Bad("'again' goes with 'belongs' null: it is what the word that is taken back had replaced");
        var undoes = belongs is null;
        if (belongs is { } says)
        {
            var work = (await _host.NowAsync([project], ct).ConfigureAwait(false)).Projects[0];
            var target = work.Pieces.FirstOrDefault(p => p.Id == piece);
            var isTask = part.StartsWith(WorkPieces.TaskPart, StringComparison.Ordinal);
            if (!isTask && !work.Pieces.Any(p => ProofOf(p, partAs) is not null)) throw new GoalStore.Refusal(GoalRefusals.NotFound, "That is no part of this project's work now");
            var proof = target is null ? null : ProofOf(target, partAs);
            if (says)
            {
                var branch = piece.StartsWith(GoalRules.Branch, StringComparison.Ordinal) ? piece[GoalRules.Branch.Length..] : null;
                if (branch is not null && branch == work.GitHub?.DefaultBranch) throw Bad("Several agents work on the default branch, so it is no piece of work");
                // Its branch may have nothing else on it yet. A task alone makes no piece of work: it would be shown nowhere.
                if (target is null && (branch is null || isTask)) throw new GoalStore.Refusal(GoalRefusals.NotFound, "There is no such piece of work now (project.work lists them)");
                if (proof is not null) return new WorkCorrectionChange(null, []);
            }
            else if (proof is null)
            {
                // Said before, and its answer was lost.
                if (_host.Goals.Read().Corrections.FirstOrDefault(c => c.Project == project.Key && c.Part == partAs && c.Piece == pieceAs && !c.Belongs) is { } said)
                    return new WorkCorrectionChange(said, []);
                throw new GoalStore.Refusal(GoalRefusals.NotFound, "That does not belong to this piece of work now");
            }
            // The piece may have had another name when the part was put there: an item's becomes its branch's.
            else if (proof == WorkLinkProofs.User && target!.Corrections.LastOrDefault(c => c.Part == partAs && c.Belongs) is { } put) (belongs, pieceAs) = (null, put.Piece);
            else if (!isTask && target!.Branch is null) throw Bad("That is what this piece of work is; put it with another piece instead");
        }
        return Store.Correct(project.Key, partAs, pieceAs, belongs, seen, undoes ? again : null);
    }

    /// <summary>The corrections of a part to put back, as <c>piece.correct</c> had answered them in <c>removed</c>; null where this is no undo.</summary>
    private List<WorkCorrection>? Again(JsonRpcRequest request, string project, string part)
    {
        const string what = "'again' is a list of corrections as 'removed' named them";
        if (!IsGiven(request, "again")) return null;
        if (request.GetParam("again") is not { ValueKind: JsonValueKind.Array } sent || sent.GetArrayLength() > MaxAgain) throw Bad(what);
        var now = _host.Time.GetUtcNow().ToUnixTimeMilliseconds();
        List<WorkCorrection> again = [];
        foreach (var one in sent.EnumerateArray())
        {
            if (one.ValueKind != JsonValueKind.Object || !one.TryGetProperty("belongs", out var belongs) || belongs.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !one.TryGetProperty("at", out var at) || at.ValueKind != JsonValueKind.Number || !at.TryGetInt64(out var ms)) throw Bad(what);
            var c = new WorkCorrection(project, part, Text(one, "piece"), belongs.GetBoolean(), ms, Text(one, "version"));
            if (!GoalRules.IsSound(c, now) || again.Any(a => a.Piece == c.Piece)) throw Bad(what);
            again.Add(c);
        }
        // Anything but a task is in one piece.
        return part.StartsWith(WorkPieces.TaskPart, StringComparison.Ordinal) || again.Count(a => a.Belongs) < 2 ? again : throw Bad(what);
    }

    /// <summary>What proves that a part is in a piece; null where it is not. A plain shell and an item that has ended are no part to be moved.</summary>
    private static string? ProofOf(WorkPiece piece, string part)
    {
        var id = part[(part.IndexOf(':') + 1)..];
        return part[..part.IndexOf(':')] switch
        {
            "pr" => piece.PullRequests.FirstOrDefault(p => $"{p.Number}" == id)?.By,
            "item" => piece.Backlog.FirstOrDefault(i => i.Id == id && i.State is not (BacklogStates.Finished or BacklogStates.Failed))?.By,
            "terminal" => piece.Terminals.FirstOrDefault(t => t.ProcessId == id && t.Agent is not null)?.By,
            _ => piece.Tasks.FirstOrDefault(t => t.Id == id)?.By,
        };
    }

    private async Task<object?> TakeAsync(string id, GoalStore.Seen seen, CancellationToken ct)
    {
        var project = Store.Read().Suggestions.FirstOrDefault(s => s.Suggestion.Id == id)?.Suggestion.Project;
        return Store.Take(id, project is null ? null : await PlacesAsync(project, ct).ConfigureAwait(false), seen);
    }

    /// <summary>The work of a project as the user is shown it.</summary>
    private async Task<GoalRules.Places> PlacesAsync(string project, CancellationToken ct) =>
        _host.Projects().FirstOrDefault(p => p.Key == project) is { } entry ? new((await _host.NowAsync([entry], ct).ConfigureAwait(false)).Projects[0].Pieces) : GoalRules.Places.None;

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
        const string unknown = "This host does not understand it; it may be a newer BeagleTerm's";
        var (sentGoals, sentLinks) = (Sent(request, "goals"), Sent(request, "links"));
        if (sentGoals.Count + sentLinks.Count > GoalStore.MaxMerge) throw Bad($"At most {GoalStore.MaxMerge} goals and links in one call; send the rest in the next");
        List<GoalNotMerged> unread = [];
        var goals = Records<Goal>(sentGoals, "id");
        var links = Records<GoalLink>(sentLinks, "project", "piece");
        var here = links.Where(l => GoalRules.IsSound(l) && !GoalProjects.IsEverywhere(l.Project)).ToList();
        var merged = Store.Merge([.. goals.Where(GoalRules.IsSound)], [.. links.Where(l => GoalRules.IsSound(l) && GoalProjects.IsEverywhere(l.Project))]);
        return merged with
        {
            Refused = [.. merged.Refused,
                .. here.Select(l => new GoalNotMerged($"{l.Project} {l.Piece}", GoalRefusals.OneHost, "This project has no address that means the same on every host, so its goals stay on the host they were chosen on")),
                .. goals.Where(g => !GoalRules.IsSound(g)).Select(g => new GoalNotMerged(g.Id ?? "", GoalRefusals.BadRequest, unknown)),
                .. links.Where(l => !GoalRules.IsSound(l)).Select(l => new GoalNotMerged(Name(l.Project, l.Piece), GoalRefusals.BadRequest, unknown)), .. unread],
        };

        // Each by itself: one that this build cannot read keeps none of the others out.
        List<T> Records<T>(IReadOnlyList<JsonElement> sent, params string[] names) where T : class
        {
            List<T> read = [];
            foreach (var one in sent)
            {
                T? record = null;
                try
                {
                    record = one.Deserialize<T>();
                    // Half a surrogate pair in a field this build does not know is read, and cannot be written.
                    JsonSerializer.Serialize(record);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { record = null; }
                if (record is not null) read.Add(record);
                else unread.Add(new(Name([.. names.Select(n => Text(one, n))]), GoalRefusals.BadRequest, unknown));
            }
            return read;
        }
    }

    private static string Name(params string?[] parts) => string.Join(' ', parts).Trim();

    private static string Text(JsonElement record, string name)
    {
        try { return record.ValueKind == JsonValueKind.Object && record.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : ""; }
        catch (InvalidOperationException) { return ""; } // Half a surrogate pair is no text.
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
        // Every project, since the limits are the host's: only what the user is shown counts, and of that not what is merged.
        var moment = await _host.NowAsync([project, .. _host.Projects().Where(p => p.Key != project.Key)], ct).ConfigureAwait(false);
        var waiting = moment.Projects.SelectMany(p => moment.Pieces(p)).Where(p => p.MergedBefore is null || p.Late is not null).SelectMany(p => p.Suggestions).Select(s => s.Id)
            .ToHashSet(StringComparer.Ordinal);
        // Gone is only what a whole look did not find: a pull request that was not read may be the work, and so may a terminal nobody can place.
        // Without the goals no suggestion is known to be shown: none is gone then, and each one counts as waiting.
        var unread = moment.Goals.State != GoalStoreStates.Ok;
        var whole = moment.NotPlaced > 0 || unread ? [] : moment.Projects.Where(p => p.GitHub is { State: GitHubWorkStates.Ok or GitHubWorkStates.NotGitHub } && !p.PullRequestsCut)
            .Select(p => p.Entry.Key).ToHashSet(StringComparer.Ordinal);
        var piece = moment.Pieces(moment.Projects[0]).FirstOrDefault(p => named is null ? p.Terminals.Any(t => t.ProcessId == processId) : p.Id == named)
            ?? throw new GoalStore.Refusal(GoalRefusals.NotFound, named is null ? "This terminal is on no work of that project; name the piece" : "There is no such piece of work now (project.work lists them)");
        var recorded = GoalRules.RecordedBy(piece.Id, _host.Items());
        return Store.Suggest(project.Key, recorded, GoalRules.NamesOf(piece), goal, title, piece.Goal?.Id,
            new GoalSuggester(processId, terminal?.Name, terminal?.Agent), await BranchOfAsync(recorded, project, ct).ConfigureAwait(false),
            s => unread || waiting.Contains(s.Id) || s.At >= moment.At, s => !waiting.Contains(s.Id) && s.At < moment.At - GoneAfterMs && whole.Contains(s.Project));
    }

    // ---- what a request says ---------------------------------------------------------------------------------------

    private static GoalStore.Refusal Bad(string text) => new(GoalRefusals.BadRequest, text);

    private static bool IsGiven(JsonRpcRequest request, string name) =>
        request.GetParam(name) is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined };

    private static string Id(JsonRpcRequest request, string name = "id") =>
        request.GetStringParam(name) is not { Length: > 0 } id ? throw Bad($"'{name}' is missing")
            : id.Length <= GoalRules.MaxIdChars ? id : throw Bad($"'{name}' is longer than any id: at most {GoalRules.MaxIdChars} characters");

    private static string ProjectKey(JsonRpcRequest request) =>
        request.GetStringParam("project") is { } key && GoalRules.IsProject(key) ? key : throw Bad("Name a goal by 'id', or a piece of work by 'project', its key, and 'piece'");

    /// <summary>What the window shows for the piece. It must say so when that is nothing, or a choice it has not heard of would be lost.</summary>
    private static GoalStore.Seen Seen(JsonRpcRequest request) => request.GetParam("seen") switch
    {
        { ValueKind: JsonValueKind.String } choice => new(choice.GetString()),
        { ValueKind: JsonValueKind.Null } => new(null),
        _ => throw Bad("'seen' is missing: the piece's 'goalChoice' as it was shown, or null where it had none"),
    };

    private static long Revision(JsonRpcRequest request) =>
        request.GetParam("revision") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var revision) ? revision
            : throw Bad("'revision' is missing: the one the change was made to");

    private static string Title(JsonRpcRequest request) =>
        GoalRules.Title(request.GetStringParam("title")) ?? throw Bad($"A goal needs a title of one line, at most {GoalRules.MaxTitleChars} characters");

    private static string? DueOn(JsonRpcRequest request) => !IsGiven(request, "dueOn") ? null
        : request.GetStringParam("dueOn") is { } day && GoalRules.IsDay(day) ? day : throw Bad("Give the day as 2027-01-15");

    private static string Piece(JsonRpcRequest request) =>
        request.GetStringParam("piece") is { } piece && GoalRules.IsPiece(piece) ? piece : throw Bad("Name a piece of work by its id, as project.work gives it");

    private static IReadOnlyList<JsonElement> Sent(JsonRpcRequest request, string name) => !IsGiven(request, name) ? []
        : request.GetParam(name) is { ValueKind: JsonValueKind.Array } all ? [.. all.EnumerateArray()] : throw Bad($"'{name}' is no list of them");
}
