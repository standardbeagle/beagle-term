using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answers.kdl against the daemon's answer path (<see cref="DaemonOverFiles"/>): a claude terminal that asks on the
/// surface "plan" with its own token, the user's window that answers, and another terminal.
///
/// Bindings (docs/features/surfaces.md):
///   ask / askAgain          surface.post {id: plan, …}, then surface.waitEvent {surfaceId: plan, waitMs, ack: []}: waiting on
///                           it is what opens its post
///   answer                  post.answer {id: the question's post, actionId: approve, values: {round}} from the window; a
///                           terminal (asker, stranger) sends it with its token, as no window
///   replyLost               surface.waitEvent {ack: []} on a connection that is gone when the reply is written
///   oldClientsReplyLost     the same without ack
///   acknowledge(Unsaved)    surface.ack {ids}, the id being the one the offer carried
///   oldClientHears(…)       surface.waitEvent without ack
///   daemonCrash             another daemon over the same file, which then has the terminal
///   liveUpgrade             the same, with the surfaces exported and imported and the posts read again, in
///                           SessionServer.AdoptHandover's order
///   exits                   the terminal's program ends
///   fills / frees           the table refuses inserts and deletes (<see cref="PostsFile.Refuse"/>), or no longer
/// Observed: post.get for the question; surface.waitEvent {waitMs: 0, ack: []} for what is offered, told apart by the round
/// each answer names; and the rows of unheard_answers.
/// </summary>
sealed class AnswersDriver : IScenarioDriver
{
    public const string Fixture = "claude-asks-in-rounds";
    private const string Surface = "plan";
    private const string Table = "unheard_answers";

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _other = "sw-other-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _askerToken;
    private readonly string _otherToken;
    /// <summary>Question → the id of its post, and the id of the answer once one was offered.</summary>
    private readonly Dictionary<string, string> _posts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _events = new(StringComparer.Ordinal);
    private readonly List<DaemonOverFiles> _ended = [];
    private DaemonOverFiles _daemon;
    private Peer _cli;
    private bool _exited;
    private bool _full;

    public AnswersDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _askerToken = ProcessTokens.Issue(_asker);
        _otherToken = ProcessTokens.Issue(_other);
        (_daemon, _cli) = Start();
    }

    private (DaemonOverFiles, Peer) Start()
    {
        var daemon = new DaemonOverFiles(_file.Path);
        if (!_exited) daemon.Terminal(_asker, "claude");
        daemon.Terminal(_other, "bash");
        return (daemon, daemon.NewPeer());
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        ProcessTokens.Revoke(_asker);
        ProcessTokens.Revoke(_other);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var inst = r.Instance!;
        switch (r.Action)
        {
            case "fills":
            case "frees":
                _full = r.Action == "fills";
                _file.Refuse(Table, _full, "INSERT", "DELETE");
                // The terminal's next wait is when the daemon removes what it could not.
                if (!_full && !_exited) await OfferedAsync();
                return Reply.Done();
            case "daemonCrash":
                _ended.Add(_daemon);
                (_daemon, _cli) = Start();
                return Reply.Done();
            case "liveUpgrade":
            {
                var donor = _daemon;
                // The successor opens its stores as it starts, before the donor hands anything over.
                var (successor, cli) = Start();
                var handed = donor.Surfaces.Store.ExportOwner(_asker);
                successor.Posts.Store.Reload();
                if (handed is not null) successor.Surfaces.Store.ImportOwner(handed);
                _ended.Add(donor);
                (_daemon, _cli) = (successor, cli);
                return Reply.Done();
            }
            case "exits":
                if (!await _daemon.EndAsync(_asker)) return Reply.Fault("the terminal did not end");
                _exited = true;
                return Reply.Done();
            case "ask":
            case "askAgain":
                return await AskAsync(inst);
            case "answer":
            {
                if (!_posts.TryGetValue(inst, out var post)) return Reply.Unsupported($"{inst} was never asked: there is no post to answer");
                var args = new JsonObject { ["id"] = post, ["actionId"] = "approve", ["values"] = new JsonObject { ["round"] = inst } };
                var peer = _daemon.Window;
                if (r.Role is "asker" or "stranger")
                {
                    peer = _cli;
                    args["callerToken"] = r.Role == "asker" ? _askerToken : _otherToken;
                }
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, peer, "post.answer", args)) ?? Reply.Done();
            }
            case "replyLost":
            case "oldClientsReplyLost":
            {
                var args = new JsonObject { ["surfaceId"] = Surface, ["waitMs"] = 0, ["callerToken"] = _askerToken };
                if (r.Action == "replyLost") args["ack"] = new JsonArray();
                return await _daemon.OnADyingConnectionAsync(_daemon.Surfaces, "surface.waitEvent", args)
                    ? Reply.Done() : Reply.Fault("the daemon did not find the connection gone");
            }
            case "acknowledge":
            case "acknowledgeUnsaved":
            {
                var offered = r.Role != "stranger" && !_exited && (await OfferedAsync()).Any(e => e.Round == inst);
                var args = AsAsker(r.Role);
                args["ids"] = new JsonArray(_events.GetValueOrDefault(inst, "e-unknown"));
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _cli, "surface.ack", args))
                    ?? (offered ? Reply.Done() : Reply.Refused("not-offered", $"{inst} was not on offer; surface.ack accepted it"));
            }
            case "oldClientHears":
            case "oldClientHearsWhileFull":
            {
                var args = AsAsker(r.Role);
                (args["surfaceId"], args["waitMs"]) = (Surface, 0);
                var frame = await Rpc.CallAsync(_daemon.Surfaces, _cli, "surface.waitEvent", args);
                if (Rpc.Refusal(frame) is { } refused) return refused;
                return Rounds(frame).Count > 0 ? Reply.Done() : Reply.Refused("not-offered", "the wait carried no answer");
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>The asker's own token; a stranger's is another terminal's, naming the asker.</summary>
    private JsonObject AsAsker(string? role) => role == "stranger"
        ? new JsonObject { ["as"] = _asker, ["callerToken"] = _otherToken }
        : new JsonObject { ["callerToken"] = _askerToken };

    private async Task<Reply> AskAsync(string inst)
    {
        var posted = await Rpc.CallAsync(_daemon.Surfaces, _cli, "surface.post", new JsonObject
        {
            ["callerToken"] = _askerToken, ["id"] = Surface, ["kind"] = "markdown", ["title"] = "Round " + inst, ["carrier"] = "mcp",
            ["data"] = new JsonObject { ["markdown"] = "Question " + inst },
            ["actions"] = new JsonArray(new JsonObject { ["id"] = "approve", ["label"] = "Approve" }),
        });
        if (Rpc.Refusal(posted) is { } refused) return refused;
        var waited = await Rpc.CallAsync(_daemon.Surfaces, _cli, "surface.waitEvent",
            new JsonObject { ["callerToken"] = _askerToken, ["surfaceId"] = Surface, ["waitMs"] = 1, ["ack"] = new JsonArray() });
        if (Rpc.Refusal(waited) is { } refusedWait) return refusedWait;
        if (Rounds(waited).Any(e => e.Round == inst)) return Reply.Refused("answered-itself", $"the wait that asks {inst} carried an answer to it");
        var listed = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.list", new JsonObject { ["all"] = true });
        if (Rpc.Refusal(listed) is { } refusedList) return Reply.Fault($"post.list refused: {refusedList.Code}");
        var open = listed.GetProperty("result").GetProperty("posts").EnumerateArray()
            .Where(p => p.GetProperty("state").GetString() == "open").Select(p => p.GetProperty("id").GetString()!).ToList();
        if (open.Count != 1) return Reply.Refused("not-open-once", $"{open.Count} open posts after asking {inst}");
        if (_posts.TryGetValue(inst, out var was) ? was != open[0] : _posts.ContainsValue(open[0]))
            return Reply.Refused("wrong-post", $"asking {inst} opened {open[0]}");
        _posts[inst] = open[0];
        return Reply.Done();
    }

    private static List<(string Id, string Round)> Rounds(JsonElement waited) =>
        waited.GetProperty("result").GetProperty("events").EnumerateArray()
            .Select(e => (e.GetProperty("eventId").GetString()!, e.GetProperty("values").GetProperty("round").GetString()!)).ToList();

    /// <summary>What the next wait of a terminal that acknowledges is offered; it stays offered.</summary>
    private async Task<List<(string Id, string Round)>> OfferedAsync()
    {
        var frame = await Rpc.CallAsync(_daemon.Surfaces, _cli, "surface.waitEvent",
            new JsonObject { ["callerToken"] = _askerToken, ["surfaceId"] = Surface, ["waitMs"] = 0, ["ack"] = new JsonArray() });
        if (Rpc.Refusal(frame) is { } refused) throw new InvalidOperationException($"surface.waitEvent refused: {refused.Code}");
        var offered = Rounds(frame);
        foreach (var (id, round) in offered) _events[round] = id;
        return offered;
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Disk": return Reply.Ok(_full ? "Full" : "Writable");
            case "Daemon": return Reply.Ok("Serving");
            case "Terminal": return Reply.Ok(_daemon.IsLive(_asker) ? "Running" : "Exited");
        }
        if (!_posts.TryGetValue(instance, out var id)) return Reply.Ok("Unasked");
        var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.get", new JsonObject { ["id"] = id });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"post.get refused: {refused.Code}");
        var post = frame.GetProperty("result").GetProperty("post");
        var state = post.GetProperty("state").GetString();
        var resolved = post.TryGetProperty("resolved", out var rs) && rs.ValueKind == JsonValueKind.Object ? rs.GetProperty("reason").GetString() : null;
        var offered = _daemon.IsLive(_asker) ? (await OfferedAsync()).Count(e => e.Round == instance) : 0;
        var rows = _file.Read($"SELECT event_json FROM {Table} WHERE owner = $v", _asker)
            .Count(j => JsonDocument.Parse(j).RootElement.GetProperty("values").GetProperty("round").GetString() == instance);
        return Reply.Ok((state, resolved, offered, rows, _daemon.IsLive(_asker)) switch
        {
            ("open", null, 0, 0, true) => "Open",
            ("open", "poster-gone", 0, 0, false) => "Abandoned",
            ("answered", "answered", 1, 1, true) => "Unheard",
            ("answered", "answered", 0, 0, _) => "Heard",
            ("answered", "answered", 0, 1, true) => "HeardUnsaved",
            ("answered", "answered", 0, 1, false) => "Kept",
            var (s, why, o, n, live) => $"Other({s}/{why}, offered {o}, {n} in the file, {(live ? "running" : "exited")})",
        });
    }
}
