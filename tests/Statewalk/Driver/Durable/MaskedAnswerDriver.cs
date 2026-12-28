using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/masked-answer-kept.kdl: a daemon over files (<see cref="DaemonOverFiles"/>) with one claude terminal that posted a form
/// with a password field and went on without waiting.
///
/// Bindings: answered = surface.action from the window; hookShows = msg.recv {hook: post-tool-use} and its msg.ack {via: hook};
/// ack* = msg.ack {ids}; turnEnds = msg.recv {hook: stop}; wait* = surface.waitEvent, then surface.ack of what it returned.
/// askedAgain* = surface.post under the same id.
/// Observed: the message's receipt and the unread count, what a surface.waitEvent that acknowledges nothing is offered, and the
/// rows of <see cref="UnheardAnswers"/>.
/// </summary>
sealed class MaskedAnswerDriver : IScenarioDriver
{
    public const string Fixture = "agent-asked-for-a-password";
    private const string Pin = "zq-9931-zq";

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly DaemonOverFiles _daemon;
    private string? _mail;
    private bool _taken, _askedAgain;

    public MaskedAnswerDriver(string directory)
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

    private JsonObject Args(JsonObject args)
    {
        args["callerToken"] = _token;
        return args;
    }

    private async Task<Reply?> PostAsync()
    {
        var posted = await Rpc.CallAsync(_daemon.Surfaces, _daemon.NewPeer(), "surface.post", Args(new JsonObject
        {
            ["id"] = "login", ["kind"] = "form", ["title"] = "Sign in", ["carrier"] = "mcp",
            ["data"] = new JsonObject
            {
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "user" }, new JsonObject { ["name"] = "pin", ["type"] = "password" }),
            },
            ["actions"] = new JsonArray(new JsonObject { ["id"] = "ok", ["label"] = "OK" }),
        }));
        return Rpc.Refusal(posted) is { } p ? Reply.Fault($"surface.post refused: {p.Code}") : null;
    }

    public async Task<Reply?> StartAsync()
    {
        if (await PostAsync() is { } fault) return fault;
        await OfferedAsync();
        await HookAsync("user-prompt-submit");
        return null;
    }

    private async Task HookAsync(string hook)
    {
        var frame = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.recv",
            Args(new JsonObject { ["render"] = "agent", ["peek"] = true, ["max"] = 50, ["hook"] = hook }));
        if (!frame.TryGetProperty("result", out var r)) return;
        var ids = new JsonArray();
        foreach (var m in r.GetProperty("messages").EnumerateArray()) ids.Add(m.GetProperty("messageId").GetString());
        if (ids.Count > 0)
            await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack", Args(new JsonObject { ["ids"] = ids, ["via"] = "hook" }));
    }

    /// <summary>What a wait is offered now; it acknowledges nothing, so it takes nothing.</summary>
    private async Task<(string? Id, string? Pin)> OfferedAsync()
    {
        var frame = await Rpc.CallAsync(_daemon.Surfaces, _daemon.NewPeer(), "surface.waitEvent",
            Args(new JsonObject { ["surfaceId"] = "login", ["waitMs"] = 0, ["ack"] = new JsonArray() }));
        if (!frame.TryGetProperty("result", out var r) || r.GetProperty("events").GetArrayLength() == 0) return (null, null);
        var e = r.GetProperty("events")[0];
        return (e.GetProperty("eventId").GetString(), e.GetProperty("values").GetProperty("pin").GetString());
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "answered":
                var pressed = await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.action", new JsonObject
                {
                    ["ownerProcessId"] = _asker, ["id"] = "login", ["actionId"] = "ok", ["values"] = new JsonObject { ["user"] = "sam", ["pin"] = Pin },
                });
                if (Rpc.Refusal(pressed) is { } a) return Reply.Fault($"surface.action refused: {a.Code}");
                if ((await OfferedAsync()).Id is not { } id) return Reply.Fault("the answer was not queued");
                _mail = AnswerMail.IdOf(id);
                return Reply.Done();
            case "hookShows":
                await HookAsync("post-tool-use");
                return Reply.Done();
            case "ackUnseen":
            case "ackShown":
                var acked = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack", Args(new JsonObject { ["ids"] = new JsonArray(_mail) }));
                return Rpc.Refusal(acked) is { } no ? Reply.Fault($"msg.ack refused: {no.Code}") : Reply.Done();
            case "turnEnds":
                await HookAsync("stop");
                return Reply.Done();
            case "askedAgain":
            case "askedAgainUnread":
                _askedAgain = true;
                return await PostAsync() ?? Reply.Done();
            case "waitTakes":
            case "waitTakesUnread":
            case "waitTakesShown":
                var (act, pin) = await OfferedAsync();
                if (act is null) return Reply.Fault("the wait found nothing");
                await Rpc.CallAsync(_daemon.Surfaces, _daemon.NewPeer(), "surface.ack", Args(new JsonObject { ["ids"] = new JsonArray(act) }));
                _taken = pin == Pin;
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var mailboxes = _daemon.Messages.Mailboxes;
        if (machine == "Value")
        {
            var (id, pin) = await OfferedAsync();
            return Reply.Ok(id is null ? _taken ? "Taken" : _askedAgain ? "Dropped" : "None" : pin == Pin ? _askedAgain ? "Superseded" : "Held" : "Other(offered without its value)");
        }
        if (machine == "Row")
        {
            if (_daemon.Posts.Store.Answers.Read(_asker) is not { } rows) return Reply.Fault("the unheard answers could not be read");
            return Reply.Ok(rows.Count > 0 ? "Unheard" : _mail is null ? "None" : "Heard");
        }
        return Reply.Ok((_mail is null ? null : mailboxes.StateOf(_mail, _asker)) switch
        {
            null => "None",
            ProcessMailboxes.Queued => mailboxes.Count(_daemon.Messages.Resolve(_asker)!.Address) > 0 ? "Unread" : "Shown",
            ProcessMailboxes.Read => "Gone",
            var other => $"Other({other})",
        });
    }
}
