using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answer-twice-race.kdl: a claude terminal that waits on one surface, and two windows that answer it
/// (<see cref="DaemonOverFiles"/>).
///
/// Bindings: button = surface.action {actionId: approve}, which parks at <c>surface.action.checked</c>; reply = post.answer
/// {actionId: reject} on another window's connection, which parks at <c>post.answer.addressed</c>. checked sends one and waits
/// until it stands there; first and second let it go on; late sends one with nothing armed. askedAgain = surface.ack, then
/// surface.post and surface.waitEvent once more.
/// Observed: how many answers surface.waitEvent {waitMs: 0, ack: []} offers the terminal, what post.get says was answered, and
/// each window's reply.
/// </summary>
sealed class AnswerTwiceRaceDriver : IScenarioDriver
{
    public const string Fixture = "one-question-in-two-windows";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly SeamControl _seams = new();
    private readonly DaemonOverFiles _daemon;
    private readonly Peer _cli;
    private readonly Dictionary<string, Flight> _answers = new(StringComparer.Ordinal);
    private string _post = "";

    public AnswerTwiceRaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _token = ProcessTokens.Issue(_asker);
        _daemon = new DaemonOverFiles(new PostsFile(directory).Path);
        _daemon.Terminal(_asker, "claude");
        _cli = _daemon.NewPeer();
    }

    public void Dispose()
    {
        _seams.Dispose();
        _daemon.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    public async Task<Reply?> StartAsync() => await AskAsync() is { } refused ? Reply.Fault($"the question was refused: {refused.Code}") : null;

    private Task<JsonElement> AskerAsync(string method, JsonObject args)
    {
        args["callerToken"] = _token;
        return Rpc.CallAsync(_daemon.Surfaces, _cli, method, args);
    }

    private async Task<Reply?> AskAsync()
    {
        static JsonObject Button(string id, string label) => new() { ["id"] = id, ["label"] = label };
        var posted = await AskerAsync("surface.post", new JsonObject
        {
            ["id"] = "plan", ["kind"] = "markdown", ["title"] = "Plan", ["carrier"] = "mcp", ["data"] = new JsonObject { ["markdown"] = "The plan" },
            ["actions"] = new JsonArray(Button("approve", "Approve"), Button("reject", "Request changes")),
        });
        if (Rpc.Refusal(posted) is { } p) return p;
        if (Rpc.Refusal(await AskerAsync("surface.waitEvent", new JsonObject { ["surfaceId"] = "plan", ["waitMs"] = 1, ["ack"] = new JsonArray() })) is { } w) return w;
        _post = _daemon.Posts.Store.OpenIn(_asker, "plan")?.Id ?? "";
        return _post == "" ? Reply.Refused("not-open", "waiting on the surface opened no post") : null;
    }

    private async Task<List<(string Id, string Action)>> OfferedAsync()
    {
        var frame = await AskerAsync("surface.waitEvent", new JsonObject { ["surfaceId"] = "plan", ["waitMs"] = 0, ["ack"] = new JsonArray() });
        return frame.GetProperty("result").GetProperty("events").EnumerateArray()
            .Select(e => (e.GetProperty("eventId").GetString()!, e.GetProperty("actionId").GetString()!)).ToList();
    }

    private static string PointOf(string window) => window == "button" ? "surface.action.checked" : "post.answer.addressed";

    private void Send(string window) => _answers[window] = window == "button"
        ? Flight.Send(window, _daemon.Surfaces, _daemon.Window, "surface.action",
            new JsonObject { ["ownerProcessId"] = _asker, ["id"] = "plan", ["actionId"] = "approve" })
        : Flight.Send(window, _daemon.Posts, OtherWindow(), "post.answer", new JsonObject { ["id"] = _post, ["actionId"] = "reject" });

    private Peer OtherWindow()
    {
        var peer = _daemon.NewPeer();
        peer.Client.TryDeclareWindow();
        return peer;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var window = r.Instance!;
        switch (r.Action)
        {
            case "askedAgain":
            {
                var ids = new JsonArray([.. (await OfferedAsync()).Select(e => (JsonNode)e.Id)]);
                if (Rpc.Refusal(await AskerAsync("surface.ack", new JsonObject { ["ids"] = ids })) is { } unheard) return unheard;
                return await AskAsync() ?? Reply.Done();
            }
            case "checked":
                _seams.Arm(window, PointOf(window));
                Send(window);
                return await _seams.UntilParkedAsync(window, PointOf(window)) ? Reply.Done() : Reply.Fault($"{window} never stood before the delivery");
            case "first":
            case "second":
                if (!_seams.Go(window)) return Reply.Fault($"{window} was not parked");
                await _answers[window].Reply.WaitAsync(Bound);
                return Reply.Done();
            case "late":
                Send(window);
                await _answers[window].Reply.WaitAsync(Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Answer")
            return Reply.Ok(!_answers.TryGetValue(instance, out var sent) ? "Unsent"
                : _seams.ParkedAt(instance) is not null ? "Checked"
                : sent.Outcome switch { "" => "Given", "answered" => "Refused", var other => $"Other({other ?? "unanswered"})" });
        var offered = await OfferedAsync();
        if (offered.Count > 1) return Reply.Ok("AnsweredTwice");
        var recorded = _daemon.Posts.Store.Get(_post)?.Answer?.ActionId;
        return Reply.Ok((offered.Count, recorded) switch
        {
            (0, null) => "Open",
            (1, { } action) when action == offered[0].Action => "Answered",
            var (n, what) => $"Other({n} offered, the post says {what ?? "nothing"})",
        });
    }
}
