using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/interview-wait.kdl: a claude terminal with one interview page (<see cref="DaemonOverFiles"/>), and the user's
/// window.
///
/// Bindings: ask / askAgain / askNext = surface.post of the next round; wait = surface.waitEvent {waitMs: 1};
/// answer* = surface.action, then surface.waitEvent {waitMs: 0} and surface.ack; waitAfter = surface.waitEvent twice, as
/// an older bctl and then with tellAnswered; dismiss* = surface.close by the user, then the event it leaves.
/// Observed: the surface's review mark and its open post.
/// </summary>
sealed class InterviewWaitDriver : IScenarioDriver
{
    public const string Fixture = "an-interview-and-its-asker";

    private readonly string _agent = "sw-agent-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly DaemonOverFiles _daemon;
    private readonly Peer _cli;
    private int _round;
    private bool _again, _answered, _dismissed;

    public InterviewWaitDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _token = ProcessTokens.Issue(_agent);
        _daemon = new DaemonOverFiles(new PostsFile(directory).Path);
        _daemon.Terminal(_agent, "claude");
        _cli = _daemon.NewPeer();
    }

    public void Dispose()
    {
        _daemon.Dispose();
        ProcessTokens.Revoke(_agent);
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    private Task<JsonElement> AgentAsync(string method, JsonObject args)
    {
        args["callerToken"] = _token;
        return Rpc.CallAsync(_daemon.Surfaces, _cli, method, args);
    }

    private async Task<Reply?> PostAsync()
    {
        _round++;
        _answered = false;
        return Rpc.Refusal(await AgentAsync("surface.post", new JsonObject
        {
            ["id"] = "decisions", ["kind"] = "frame", ["title"] = "Decisions", ["carrier"] = "mcp", ["placement"] = "panel",
            ["data"] = new JsonObject { ["html"] = "<p>interview</p>", ["app"] = "beagle-interview/1", ["status"] = "asking", ["round"] = _round },
        }));
    }

    private async Task<JsonElement> WaitAsync(int waitMs, bool tellAnswered = false) => (await AgentAsync("surface.waitEvent", new JsonObject
    {
        ["surfaceId"] = "decisions", ["waitMs"] = waitMs, ["tellAnswered"] = tellAnswered, ["ack"] = new JsonArray(),
    })).GetProperty("result");

    /// <summary>The one event of that type the asker is offered, acknowledged; its round, or null when there is not exactly one.</summary>
    private async Task<int?> HearAsync(string type)
    {
        var events = (await WaitAsync(0)).GetProperty("events").EnumerateArray().Where(e => e.GetProperty("type").GetString() == type).ToList();
        if (events.Count != 1) return null;
        await AgentAsync("surface.ack", new JsonObject { ["ids"] = new JsonArray(events[0].GetProperty("eventId").GetString()) });
        return events[0].GetProperty("values").GetProperty("round").GetInt32();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "ask":
            case "askNext":
                _again = false;
                return await PostAsync() ?? Reply.Done();
            case "askAgain":
                _again = true;
                return await PostAsync() ?? Reply.Done();
            case "wait":
                await WaitAsync(1);
                return Reply.Done();
            case "answer":
            case "answerAgain":
            {
                var refused = Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.action", new JsonObject
                {
                    ["ownerProcessId"] = _agent, ["id"] = "decisions", ["actionId"] = "answer", ["values"] = new JsonObject { ["round"] = _round },
                }));
                if (refused is not null) return refused;
                _answered = true;
                return await HearAsync("action") == _round ? Reply.Done() : Reply.Fault("the answer did not reach the asker with its round");
            }
            case "waitAfter":
            {
                await WaitAsync(1);
                var told = await WaitAsync(1, tellAnswered: true);
                return told.TryGetProperty("answered", out var answered) && answered.GetBoolean() && told.GetProperty("events").GetArrayLength() == 0
                    ? Reply.Done() : Reply.Fault("the wait was not told that the round is answered");
            }
            case "dismiss":
            case "dismissAgain":
            {
                var refused = Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.close",
                    new JsonObject { ["ownerProcessId"] = _agent, ["id"] = "decisions", ["by"] = "user" }));
                if (refused is not null) return refused;
                _dismissed = true;
                return await HearAsync("dismissed") == _round ? Reply.Done() : Reply.Fault("the dismissal did not say its round");
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var surface = _daemon.Surfaces.Store.Get(_agent, "decisions");
        var open = _daemon.Surfaces.Delivery.Posts.OpenIn(_agent, "decisions") is not null;
        var state = surface?.Review?.State switch
        {
            null when surface is null => _dismissed ? "Dismissed" : "None",
            null => "Posted",
            SurfaceReview.Submitted when !open => "Answered",
            SurfaceReview.Pending when _answered => "Reopened",
            SurfaceReview.Pending => _again ? "Again" : "Waited",
            var other => $"Other({other}, open {open})",
        };
        return Task.FromResult(Reply.Ok(state));
    }
}
