using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>
/// The wire of <see cref="ProofService"/> (<c>bctl proof</c>, the <c>proof_*</c> tools, the window and the phone):
/// <c>proof.list</c>, <c>proof.read</c>; <c>proof.begin</c>, <c>proof.part</c>, <c>proof.skip</c> to hand in; <c>proof.accept</c>,
/// <c>proof.sendBack</c>; <c>proof.write</c> for the texts made from it (<see cref="ProofDrafts"/>), which <c>proof.list</c> names and
/// <c>proof.read</c> reads as the kind <c>draft</c>; <c>proof.settings</c> and <c>proof.set</c> for what is asked for and how much is kept; and the push <c>proof.changed {proof}</c> to every window.
/// <para>
/// <b>Who may do what.</b> A terminal hands in for the item it runs, and for no other. Accepting and sending back are the user's: a request
/// with a terminal's token, or on a connection that ever showed one, is refused. So are the names to take out, the limits and the rule for old
/// videos. What is asked for a terminal may set too: it counts for the tasks that start afterwards, never for its own. A file comes as bytes, never as a path to read.
/// </para>
/// </summary>
internal sealed class ProofRpcHandler : RpcHandlerBase
{
    internal const string ListMethod = "proof.list", ReadMethod = "proof.read", BeginMethod = "proof.begin", PartMethod = "proof.part",
        SkipMethod = "proof.skip", AcceptMethod = "proof.accept", SendBackMethod = "proof.sendBack", SettingsMethod = "proof.settings", SetMethod = "proof.set", WriteMethod = "proof.write", Push = "proof.changed";
    internal const int MaxListed = 200;

    private readonly Func<string, BacklogItem?> _item;
    private readonly Func<IEnumerable<ServerClient>> _windows;

    internal ProofService Service { get; }

    /// <summary>The user sent it back: takes the comment to the task's agent. Returns what came of it, for the user; null: it has it.</summary>
    internal Func<ProofRecord, CancellationToken, Task<string?>>? TellAgent { get; set; }

    /// <summary>Keeps the user's notice about a task's proof as its record is.</summary>
    internal ProofNotices? Notices { get; set; }

    /// <summary>The texts written from proof; null: none are written here (tests).</summary>
    internal ProofDrafts? Drafts
    {
        get;
        set
        {
            field = value;
            if (value is not null) value.Changed = draft => Tell(new { draft = Wire(draft) });
        }
    }

    public ProofRpcHandler(ProofService service, Func<string, BacklogItem?> item, Func<IEnumerable<ServerClient>> windows)
    {
        (Service, _item, _windows) = (service, item, windows);
        service.Changed = Say;
        // Literal names, beside the consts: bctl's capability test reads the daemon's source for them.
        Register("proof.list", RpcWork.Plumbing, Answer(HandleList));
        Register("proof.read", RpcWork.Plumbing, Answer(HandleRead));
        Register("proof.begin", RpcWork.Plumbing, Answer(HandleBegin));
        Register("proof.part", RpcWork.Plumbing, Answer(HandlePart));
        Register("proof.skip", RpcWork.Plumbing, Answer(HandleSkip));
        Register("proof.accept", RpcWork.Plumbing, Answer(HandleAccept));
        Register("proof.sendBack", RpcWork.Plumbing, HandleSendBackAsync);
        Register("proof.write", RpcWork.Plumbing, Answer(HandleWrite));
        Register("proof.settings", RpcWork.Plumbing, Answer((client, request) => SettingsWire(!CallerIdentity.IsTerminal(client, request))));
        Register("proof.set", RpcWork.Plumbing, Answer(HandleSet));
    }

    internal void CleanupClient(string clientId) => Service.ClientGone(clientId);

    private void Say(ProofRecord record)
    {
        Tell(new { proof = Wire(record) });
        // Not here: a record can change under the service's lock, and the posts and the texts have locks of their own.
        if (Notices is { } notices) _ = Task.Run(() => notices.Sync(record.ItemId));
        if (Drafts is { } drafts) _ = Task.Run(() =>
        {
            try { drafts.Follow(record); }
            catch (Exception ex) when (ex is ProofService.Refusal or IOException or UnauthorizedAccessException or JsonException) { ServerLog.Log($"proof: no text is written for {record.ItemId} now ({ex.GetType().Name}); the next look tries again"); }
        });
    }

    private void Tell(object what)
    {
        var frame = JsonRpcProtocol.SerializeNotification(Push, what);
        foreach (var window in _windows()) _ = window.WriteLineAsync(frame, CancellationToken.None);
    }

    internal static object Wire(ProofDraft d) => new
    {
        id = d.Id, kind = d.Kind, title = d.Title, project = d.Project, projectName = d.ProjectName, stage = Camel(d.Stage), askedAt = d.AskedAt, writtenAt = d.WrittenAt,
        from = d.From, to = d.To, bytes = d.Bytes, problem = d.Problem, remarks = d.Remarks, writer = d.Writer, reviewer = d.Reviewer, rewriteProblem = d.RewriteProblem, turn = d.Turn,
    };

    private static string Camel<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    internal static object Wire(ProofRecord r) => new
    {
        id = r.ItemId, title = r.Title, project = r.Project, projectName = r.ProjectName, stage = Camel(r.Stage), missing = r.Missing,
        asked = r.Asked.Select(a => new { kind = a.Kind, ifItApplies = a.IfItApplies }),
        pieces = r.Pieces.Select(p => new { kind = p.Kind, file = p.File, bytes = p.Bytes, shows = p.Shows, commit = p.Commit, at = p.At, withheld = p.Withheld, goneAt = p.GoneAt }),
        reasons = r.Reasons.Select(w => new { kind = w.Kind, why = w.Why, at = w.At }),
        beganAt = r.BeganAt, changedAt = r.ChangedAt, finishedAt = r.FinishedAt, comment = r.Comment, bytes = r.Bytes,
    };

    private static Func<ServerClient, JsonRpcRequest, CancellationToken, Task> Answer(Func<ServerClient, JsonRpcRequest, object> work) => async (client, request, ct) =>
    {
        object answer;
        try { answer = work(client, request); }
        catch (Exception ex) when (ex is ProofService.Refusal or IOException or UnauthorizedAccessException or JsonException) { await RefuseAsync(client, request, ex, ct); return; }
        await client.ReplyAsync(request, answer, ct);
    };

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, Exception ex, CancellationToken ct)
    {
        if (ex is ProofService.Refusal refused) return client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, refused.Message, new { reason = refused.Reason }, ct);
        ServerLog.Log($"proof: {request.Method} failed ({ex.GetType().Name}: {ex.Message})");
        return client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, "The proof of this computer can't be read or written now", new { reason = "disk" }, ct);
    }

    private object HandleList(ServerClient client, JsonRpcRequest request)
    {
        var (id, project) = (request.GetStringParam("id"), request.GetStringParam("project"));
        var drafts = (Drafts?.List() ?? []).Where(d => id is not null ? d.Id == id : project is null || d.Project == project).GroupBy(d => d.Kind).SelectMany(k => k.Take(ProofDrafts.MaxListed)).Select(Wire);
        if (id is not null) return new { drafts, proofs = ProofStore.IsItem(id) && Service.Store.Get(id) is { } one ? new[] { Wire(one) } : [], more = false };
        var all = Service.Store.List().Where(r => project is null || r.Project == project).ToList();
        // Of all of them: a project whose work is not among the last changed can still be summed up.
        var projects = all.Where(r => r.Stage != ProofStage.Open).Select(r => r.Project).Distinct(StringComparer.Ordinal);
        return new { drafts, projects, proofs = all.Take(MaxListed).Select(Wire), more = all.Count > MaxListed };
    }

    private object HandleRead(ServerClient client, JsonRpcRequest request)
    {
        var offset = request.GetParam("offset") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var at) ? at : 0;
        var (id, kind) = (Named(request, "id"), Named(request, "kind"));
        if (kind == "draft")
        {
            if (Drafts is not { } drafts || !ProofDrafts.IsSummary(id) && !ProofStore.IsItem(id) || drafts.Get(id) is not { WrittenAt: not null }) throw new ProofService.Refusal("not-found", "That text is not written");
            var text = drafts.Read(id);
            if (offset < 0 || offset > text.Length) throw new ProofService.Refusal("bad-offset", "That is past the end of the text");
            var part = text.AsSpan((int)offset, (int)Math.Min(ProofService.MaxPartBytes, text.Length - offset));
            return new { data = Convert.ToBase64String(part), offset, length = (long)text.Length, file = id + ".md" };
        }
        var (data, length, file) = Service.Read(id, kind, offset);
        return new { data = Convert.ToBase64String(data), offset, length, file };
    }

    private object HandleBegin(ServerClient client, JsonRpcRequest request)
    {
        var id = ItemOfCaller(client, request);
        var bytes = request.GetParam("bytes") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var size) ? size : 0;
        var upload = Service.BeginFile(client.Id, _item(id), id, Named(request, "kind"), Named(request, "name"), Named(request, "shows"),
            request.GetStringParam("commit") is { Length: > 0 } commit ? commit : null, bytes, request.GetStringParam("sha256"));
        return new { upload, partBytes = ProofService.MaxPartBytes };
    }

    private object HandlePart(ServerClient client, JsonRpcRequest request)
    {
        var offset = request.GetParam("offset") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var at) ? at : -1;
        var (received, done) = Service.Part(client.Id, request.GetStringParam("upload"), offset, request.GetStringParam("data"));
        return new { received, done = done is not null, proof = done is null ? null : Wire(done) };
    }

    private object HandleSkip(ServerClient client, JsonRpcRequest request)
    {
        var id = ItemOfCaller(client, request);
        return new { proof = Wire(Service.Explain(_item(id), id, Named(request, "kind"), Named(request, "why"))) };
    }

    private object HandleAccept(ServerClient client, JsonRpcRequest request)
    {
        OnlyTheUser(client, request);
        return new { proof = Wire(Service.Accept(Named(request, "id"), Seen(request))) };
    }

    /// <summary><c>proof.write {id}</c>: that text again; <c>proof.write {project, from, to}</c>: a summary of it. The user's: it uses their accounts.</summary>
    private object HandleWrite(ServerClient client, JsonRpcRequest request)
    {
        OnlyTheUser(client, request, "has texts written");
        if (Drafts is not { } drafts) throw new ProofService.Refusal("unsupported", "No texts are written on this computer");
        if (request.GetStringParam("id") is { } id)
            return new { draft = Wire((ProofStore.IsItem(id) || ProofDrafts.IsSummary(id) ? drafts.Again(id) : null) ?? throw new ProofService.Refusal("not-found", "There are no facts to write it from")) };
        var (from, to) = (Day("from"), Day("to"));
        if (to <= from) throw new ProofService.Refusal("bad-request", "The time ends before it begins");
        return new { draft = Wire(drafts.Summarize(Named(request, "project", BacklogRpcHandler.MaxKeyChars), from, to) ?? throw new ProofService.Refusal("not-found", "No work of this project was finished with proof in that time")) };

        // With its distance from UTC, which makes them the days of the user's calendar.
        DateTimeOffset Day(string name) => DateTimeOffset.TryParse(Named(request, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at : throw new ProofService.Refusal("bad-request", $"'{name}' is no time");
    }

    /// <param name="names">With the private names themselves: they are for the user alone.</param>
    private object SettingsWire(bool names)
    {
        var now = Service.Settings.Now;
        return new
        {
            wishes = ProofSettings.Words(now.Wishes),
            projects = now.Projects.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { key = p.Key, wishes = ProofSettings.Words(p.Value) }),
            privateNames = names ? now.Private : null, privateCount = now.Private.Count,
            taskMb = now.TaskMegabytes, hostGb = now.HostGigabytes, oldVideos = now.OldVideosWord, writer = now.Writer.ToString(), reviewer = now.Reviewer.ToString(), usedBytes = Service.UsedBytes(), problem = Service.Settings.Problem,
        };
    }

    /// <summary><c>proof.set {wishes?: {kind: word}, project?: {key, wishes: {kind: word}}, privateNames?, taskMb?, hostGb?, oldVideos?, writer?, reviewer?}</c>: a project's wishes are
    /// all it has afterwards; none: it has this computer's. The names and a project are two lists of the file, so one request changes one of them.</summary>
    private object HandleSet(ServerClient client, JsonRpcRequest request)
    {
        var (names, own) = (Given(request, "privateNames"), Given(request, "project"));
        var lines = new List<(string, string)>();
        foreach (var (field, setting) in new[] { ("taskMb", "task-mb"), ("hostGb", "host-gb"), ("oldVideos", "old-videos"), ("writer", "writer"), ("reviewer", "reviewer") })
            if (Given(request, field) is { } value) lines.Add((setting, value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? value.ToString() : throw Malformed()));
        if (lines.Count > 0 || names is not null) OnlyTheUser(client, request, "changes that", window: false);
        if (Given(request, "wishes") is { } wishes) lines.AddRange(WishesIn(wishes).Select(w => (w.Key, ProofSettings.Word(w.Value))));
        if (names is not null && own is not null) throw Malformed();

        var settings = Service.Settings;
        (string, IReadOnlyList<string>)? list = null;
        if (names is { } given)
        {
            if (given.ValueKind != JsonValueKind.Array || given.EnumerateArray().Any(n => n.ValueKind != JsonValueKind.String)) throw Malformed();
            list = ("private", [.. given.EnumerateArray().Select(n => n.GetString()!.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)]);
        }
        else if (own is { ValueKind: JsonValueKind.Object } project)
        {
            if (!project.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String || k.GetString() is not { Length: > 0 and <= BacklogRpcHandler.MaxKeyChars } key
                || key.Any(char.IsControl) || key != key.Trim() || !project.TryGetProperty("wishes", out var its)) throw Malformed();
            // Twice: what somebody wrote into the file just now counts once two looks found it.
            settings.Look();
            settings.Look();
            list = ("project", settings.Now.ProjectLines(key, WishesIn(its)));
        }
        else if (own is not null) throw Malformed();
        // The words are made for the user (SettingsFile).
        return settings.Write(lines, list) is { } problem ? throw new ProofService.Refusal("bad-request", $"Not saved: {problem}") : SettingsWire(!CallerIdentity.IsTerminal(client, request));

        static JsonElement? Given(JsonRpcRequest request, string name) => request.GetParam(name) is { ValueKind: not JsonValueKind.Null } value ? value : null;
        static ProofService.Refusal Malformed() => new("bad-request", "The settings are malformed");
        static IReadOnlyDictionary<string, ProofWish> WishesIn(JsonElement wishes)
        {
            if (wishes.ValueKind != JsonValueKind.Object || wishes.EnumerateObject().Any(w => w.Value.ValueKind != JsonValueKind.String)) throw Malformed();
            try { return ProofSettings.ParseWishes(string.Join(',', wishes.EnumerateObject().Select(w => $"{w.Name}={w.Value.GetString()}"))); }
            catch (FormatException ex) { throw new ProofService.Refusal("bad-request", $"Not saved: {ex.Message}"); }
        }
    }

    private async Task HandleSendBackAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        ProofRecord record;
        try
        {
            OnlyTheUser(client, request);
            record = Service.SendBack(Named(request, "id"), Seen(request), Named(request, "comment", ProofService.MaxCommentChars));
        }
        catch (Exception ex) when (ex is ProofService.Refusal or IOException or UnauthorizedAccessException or JsonException) { await RefuseAsync(client, request, ex, ct); return; }
        // On record first; that the agent could not be told does not take it back.
        string? untold;
        try { untold = TellAgent is { } tell ? await tell(record, CancellationToken.None).ConfigureAwait(false) : "Nobody can reach its agent here"; }
        catch (Exception ex)
        {
            ServerLog.Log($"proof: the agent of {record.ItemId} was not told that its proof was sent back ({ex.GetType().Name})");
            untold = "Its agent could not be told";
        }
        await client.ReplyAsync(request, new { proof = Wire(record), untold }, ct);
    }

    private static string Named(JsonRpcRequest request, string name, int most = 1000) =>
        request.GetStringParam(name) is { Length: > 0 } value && value.Length <= most ? value : throw new ProofService.Refusal("bad-request", $"'{name}' is missing or too long");

    private string ItemOfCaller(ServerClient client, JsonRpcRequest request)
    {
        var id = Named(request, "id");
        if (CallerIdentity.Of(client, request).ProcessId is { } pid ? _item(id)?.ProcessId != pid : CallerIdentity.IsTerminal(client, request))
            throw new ProofService.Refusal("not-yours", "A terminal hands in proof only for the task it runs");
        return id;
    }

    private static DateTime Seen(JsonRpcRequest request) =>
        DateTimeOffset.TryParse(Named(request, "seen", 40), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime
            : throw new ProofService.Refusal("bad-request", "'seen' is the changedAt of the proof that was looked at");

    /// <param name="window">Only from a window: a program that shows no token is not enough.</param>
    private static void OnlyTheUser(ServerClient client, JsonRpcRequest request, string does = "accepts proof or sends it back", bool window = true)
    {
        client.TryDeclareWindow(request);
        if (CallerIdentity.IsTerminal(client, request) || (window && !client.IsWindow)) throw new ProofService.Refusal("terminal-refused", $"Only the user {does}");
    }
}
