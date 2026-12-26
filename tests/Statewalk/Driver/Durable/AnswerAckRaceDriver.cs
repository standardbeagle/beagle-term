using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answer-ack-race.kdl: a daemon that has just started over a file holding one answer its terminal heard from the
/// daemon before (<see cref="DaemonOverFiles"/>).
///
/// Bindings: waitReads / waitFindsNothing = surface.waitEvent {waitMs: 0, ack: []} on its own connection, as the actor
/// "wait", which parks at <c>surface.unheard.read</c> for waitReads; waitAnswers and waitAnswersThenAck let it go on;
/// ackSent / ackBlocked = surface.ack {ids} on another connection. Observed: the row in the file, whether the
/// acknowledgement was answered, and whether the wait's reply carries an answer acknowledged before it went on.
/// </summary>
sealed class AnswerAckRaceDriver : IScenarioDriver
{
    public const string Fixture = "one-answer-in-the-file";
    private const string Point = "surface.unheard.read";

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly SeamControl _seams = new();
    private DaemonOverFiles _daemon;
    private DaemonOverFiles? _before;
    private string _event = "";
    private Flight? _ack;
    private Flight? _wait;
    private bool _ackedBeforeItWentOn;

    public AnswerAckRaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _token = ProcessTokens.Issue(_asker);
        _daemon = new DaemonOverFiles(_file.Path);
        _daemon.Terminal(_asker, "claude");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _daemon.Dispose();
        _before?.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    private JsonObject Args(JsonObject args)
    {
        args["callerToken"] = _token;
        return args;
    }

    private JsonObject WaitArgs(int waitMs) => Args(new JsonObject { ["surfaceId"] = "plan", ["waitMs"] = waitMs, ["ack"] = new JsonArray() });

    public async Task<Reply?> StartAsync()
    {
        var cli = _daemon.NewPeer();
        var posted = await Rpc.CallAsync(_daemon.Surfaces, cli, "surface.post", Args(new JsonObject
        {
            ["id"] = "plan", ["kind"] = "markdown", ["title"] = "Plan", ["carrier"] = "mcp",
            ["data"] = new JsonObject { ["markdown"] = "The plan" },
            ["actions"] = new JsonArray(new JsonObject { ["id"] = "approve", ["label"] = "Approve" }),
        }));
        if (Rpc.Refusal(posted) is { } p) return Reply.Fault($"surface.post refused: {p.Code}");
        await Rpc.CallAsync(_daemon.Surfaces, cli, "surface.waitEvent", WaitArgs(1));
        var listed = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.list", new JsonObject { ["all"] = true });
        var post = listed.GetProperty("result").GetProperty("posts")[0].GetProperty("id").GetString();
        var answered = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.answer", new JsonObject { ["id"] = post, ["actionId"] = "approve" });
        if (Rpc.Refusal(answered) is { } a) return Reply.Fault($"post.answer refused: {a.Code}");
        var heard = await Rpc.CallAsync(_daemon.Surfaces, cli, "surface.waitEvent", WaitArgs(0));
        _event = heard.GetProperty("result").GetProperty("events")[0].GetProperty("eventId").GetString()!;
        _before = _daemon;
        _daemon = new DaemonOverFiles(_file.Path);
        _daemon.Terminal(_asker, "claude");
        return null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "ackSent":
            case "ackBlocked":
                _ack = Flight.Send("ack", _daemon.Surfaces, _daemon.NewPeer(), "surface.ack", Args(new JsonObject { ["ids"] = new JsonArray(_event) }));
                if (r.Action == "ackBlocked") await _seams.SettleAsync("ack", _ack.Reply);
                else await _seams.ParkedOrEndedAsync("ack", _ack.Reply);
                return Reply.Done();
            case "waitReads":
            case "waitFindsNothing":
                if (r.Action == "waitReads") _seams.Arm("wait", Point);
                _ackedBeforeItWentOn = _ack?.Outcome == "";
                _wait = Flight.Send("wait", _daemon.Surfaces, _daemon.NewPeer(), "surface.waitEvent", WaitArgs(0));
                await _seams.ParkedOrEndedAsync("wait", _wait.Reply);
                return Reply.Done();
            case "waitAnswers":
            case "waitAnswersThenAck":
                _ackedBeforeItWentOn = _ack?.Outcome == "";
                if (!_seams.Go("wait")) return Reply.Fault("the wait was not parked");
                await _wait!.Reply.WaitAsync(TimeSpan.FromSeconds(20));
                if (_ack is not null) await _ack.Reply.WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Answer" => _file.Read("SELECT id FROM unheard_answers WHERE id = $v", _event).Count == 1 ? "OnDisk" : "Removed",
        "Ack" => _ack is null ? "Unsent" : _ack.Outcome switch { null => "Blocked", "" => "Answered", var code => $"Other({code})" },
        _ => _wait is null ? "Unsent"
            : _seams.ParkedAt("wait") == Point ? "Reading"
            : _wait.Outcome switch
            {
                null => "Other(unanswered, not parked)",
                "" => _ackedBeforeItWentOn && _wait.Result!.Value.GetProperty("events").GetArrayLength() > 0 ? "Stale" : "Answered",
                var code => $"Other({code})",
            },
    }));
}
