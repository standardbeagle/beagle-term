using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answer-is-heard.kdl: a daemon over files (<see cref="DaemonOverFiles"/>) with one claude terminal that asked the user
/// a question with options and went on without waiting.
///
/// Bindings: answeredNoWait / answeredToWait = post.answer from the window (answeredToWait then takes the open wait's reply);
/// waitStarts = notice.waitAction {timeoutMs: 20000} in flight; waitTakes* = notice.waitAction {timeoutMs: 1}; the hooks are
/// msg.recv {render: "agent", peek, hook} then msg.ack {via: "hook"} for what it showed, as <c>bctl msg hook</c> does —
/// toolUse post-tool-use, prompt* user-prompt-submit, sessionStart* session-start, turnEnds* and stopShows stop; turnInterrupted and turnLost send nothing; ackShown = msg.ack {ids} without a via, as <c>bctl msg ack</c>; ackAllUnseen = msg.ack {all}. Observed: the act's row in
/// unheard_answers, whether a hook gave the words to a conversation that had them, the message's receipt and the unread count, and whether the answer's words reached the agent in a wait's
/// reply or in the context of a turn that then ended (Knows).
/// </summary>
sealed class AnswerHeardDriver : IScenarioDriver
{
    public const string Fixture = "agent-asked-without-waiting";
    private const string Words = "Postgres";

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly DaemonOverFiles _daemon;
    private string _post = "";
    private bool _answered;
    private Flight? _wait;
    /// <summary>The conversation holds the answer's words; a crash or a compaction takes them.</summary>
    private bool _shownThisTurn;
    private bool _repeated;
    private bool _knows;

    public AnswerHeardDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _token = ProcessTokens.Issue(_asker);
        _daemon = new DaemonOverFiles(_file.Path);
        _daemon.Terminal(_asker, "claude");
    }

    public void Dispose()
    {
        _daemon.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    public async Task<Reply?> StartAsync()
    {
        var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.post", new JsonObject
        {
            ["callerToken"] = _token, ["kind"] = "action", ["title"] = "Which database?", ["scope"] = "host",
            ["question"] = new JsonObject
            {
                ["options"] = new JsonArray(
                    new JsonObject { ["id"] = "pg", ["label"] = Words }, new JsonObject { ["id"] = "sqlite", ["label"] = "SQLite" }),
            },
        });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"notice.post refused: {refused.Code}");
        _post = frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString()!;
        // The plugin's hooks run from the first prompt: the daemon knows this agent says when its turns end.
        await HookAsync("user-prompt-submit");
        return null;
    }

    private async Task<Reply?> AnswerAsync()
    {
        var answered = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.answer", new JsonObject { ["id"] = _post, ["choices"] = new JsonArray("pg") });
        if (Rpc.Refusal(answered) is { } a) return Reply.Fault($"post.answer refused: {a.Code}");
        _answered = true;
        return null;
    }

    /// <summary>One hook: what it puts in the agent's context, acknowledged as the hook does.</summary>
    private async Task HookAsync(string hook)
    {
        var frame = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.recv", new JsonObject
        {
            ["callerToken"] = _token, ["render"] = "agent", ["peek"] = true, ["max"] = 50, ["hook"] = hook,
        });
        if (!frame.TryGetProperty("result", out var r)) return;
        var ids = new JsonArray();
        foreach (var m in r.GetProperty("messages").EnumerateArray()) ids.Add(m.GetProperty("messageId").GetString());
        if (r.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.String && c.GetString()!.Contains(Words, StringComparison.Ordinal))
        {
            _repeated |= _shownThisTurn;
            _shownThisTurn = true;
        }
        if (ids.Count > 0)
            await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack", new JsonObject { ["callerToken"] = _token, ["ids"] = ids, ["via"] = "hook" });
    }

    private void Took(JsonElement frame)
    {
        if (frame.TryGetProperty("result", out var r) && r.TryGetProperty("answer", out var a) && a.GetRawText().Contains("pg", StringComparison.Ordinal))
            _knows = true;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "answeredNoWait":
                return await AnswerAsync() ?? Reply.Done();
            case "waitStarts":
                _wait = Flight.Send("wait", _daemon.Posts, _daemon.NewPeer(), "notice.waitAction",
                    new JsonObject { ["callerToken"] = _token, ["id"] = _post, ["timeoutMs"] = 20000 });
                // Open before the user answers: the daemon counts it.
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
                while (!_daemon.Posts.IsWaitedOn(_post))
                {
                    if (DateTime.UtcNow > until) return Reply.Fault("the wait never opened");
                    await Task.Delay(5);
                }
                return Reply.Done();
            case "answeredToWait":
                if (await AnswerAsync() is { } failed) return failed;
                Took(await _wait!.Reply.WaitAsync(TimeSpan.FromSeconds(20)));
                return Reply.Done();
            case "waitTakesUnread":
            case "waitTakesShown":
                Took(await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.waitAction",
                    new JsonObject { ["callerToken"] = _token, ["id"] = _post, ["timeoutMs"] = 1 }));
                return Reply.Done();
            case "toolUse":
                await HookAsync("post-tool-use");
                return Reply.Done();
            case "stopShows":
                // The Stop hook blocks the stop with the mail: the turn goes on, now holding it.
                await HookAsync("stop");
                return Reply.Done();
            case "promptShows":
            case "prompt":
            case "promptQueued":
                _lastHook = "Working";
                await HookAsync("user-prompt-submit");
                return Reply.Done();
            case "sessionStarts":
            case "sessionStartShows":
            case "sessionStartShowsAgain":
                _lastHook = "Working";
                await HookAsync("session-start");
                return Reply.Done();
            case "ackAllUnseen":
                await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack", new JsonObject { ["callerToken"] = _token, ["all"] = true });
                return Reply.Done();
            case "ackShown":
                var acked = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack",
                    new JsonObject { ["callerToken"] = _token, ["ids"] = new JsonArray(_lastId) });
                if (Rpc.Refusal(acked) is { } no) return Reply.Fault($"msg.ack refused: {no.Code}");
                if (acked.GetProperty("result").GetProperty("acked").GetInt32() == 1 && _shownThisTurn) _knows = true;
                return Reply.Done();
            case "turnEndsHearing":
            case "turnEnds":
                await HookAsync("stop");
                if (_shownThisTurn) _knows = true;
                _shownThisTurn = false;
                _lastHook = "Idle";
                return Reply.Done();
            case "turnInterrupted":
                _lastHook = "Idle";
                return Reply.Done();
            case "turnLost":
                _shownThisTurn = false;
                _lastHook = "Fresh";
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private string? _lastId;

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var row = _file.Read("SELECT id FROM unheard_answers WHERE owner = $v", _asker);
        if (row.Count > 0) _lastId = AnswerMail.IdOf(row[0]);
        var mailboxes = _daemon.Messages.Mailboxes;
        return Task.FromResult(Reply.Ok(machine switch
        {
            "Act" => !_answered ? "None" : row.Count > 0 ? "Queued" : "Heard",
            "Mail" => (_lastId is null ? null : mailboxes.StateOf(_lastId, _asker)) switch
            {
                null => "None",
                ProcessMailboxes.Queued => mailboxes.Count(_daemon.Messages.Resolve(_asker)!.Address) > 0 ? "Unread" : "Shown",
                ProcessMailboxes.Read => "Gone",
                var other => $"Other({other})",
            },
            "Agent" => _wait is { Reply.IsCompleted: false } ? "Waiting" : _lastHook,
            "Repeats" => _repeated ? "Some" : "None",
            _ => _knows ? "Yes" : "No",
        }));
    }

    /// <summary>Where the agent's turn is, by the last hook sent (an interrupt and a crash send none).</summary>
    private string _lastHook = "Working";
}
