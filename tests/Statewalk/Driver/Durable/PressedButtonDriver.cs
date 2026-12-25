using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/pressed-button.kdl: a claude terminal that posted a page with two buttons and does not wait on it
/// (<see cref="DaemonOverFiles"/>), and the user's window.
///
/// Bindings: pressed = surface.action {ship}; pressedAgain = the same and then {change} without the change flag, both refused as answer-given;
/// changed* = surface.action {change, change: true}; sameAgainAfterHeard = the same with {ship}; updated = surface.update {state}; redrawn / postedAfterHeard = surface.post, unchanged; newPage = surface.post with other
/// data; waitTakes* = surface.waitEvent {waitMs: 0} then surface.ack; acked = msg.ack {ids}. Observed: what surface.list says is
/// chosen, what surface.waitEvent offers (never waiting, so it asks nothing), and that the mailbox holds one message for each.
/// Its two overlaps are tested in <c>SurfaceRpcTests.UnheardAnswers</c>.
/// </summary>
sealed class PressedButtonDriver : IScenarioDriver
{
    public const string Fixture = "a-page-with-buttons";

    private readonly string _agent = "sw-agent-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly DaemonOverFiles _daemon;
    private readonly Peer _cli;
    private int _version;
    /// <summary>Presses the daemon took and the agent has not said it heard.</summary>
    private int _taken;

    public PressedButtonDriver(string directory)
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

    public async Task<Reply?> StartAsync() => await PostAsync() is { } refused ? Reply.Fault($"the page was refused: {refused.Code}") : null;

    private Task<JsonElement> AgentAsync(string method, JsonObject args)
    {
        args["callerToken"] = _token;
        return Rpc.CallAsync(_daemon.Surfaces, _cli, method, args);
    }

    private async Task<Reply?> PostAsync()
    {
        static JsonObject Button(string id, string label) => new() { ["id"] = id, ["label"] = label };
        return Rpc.Refusal(await AgentAsync("surface.post", new JsonObject
        {
            ["id"] = "pictures", ["kind"] = "markdown", ["title"] = "Pictures", ["carrier"] = "mcp",
            ["data"] = new JsonObject { ["markdown"] = $"Version {_version}" },
            ["actions"] = new JsonArray(Button("ship", "Looks good"), Button("change", "Needs changes")),
        }));
    }

    private async Task<Reply?> PressAsync(string actionId, bool change = false)
    {
        var args = new JsonObject { ["ownerProcessId"] = _agent, ["id"] = "pictures", ["actionId"] = actionId };
        if (change) args["change"] = true;
        var refused = Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.action", args));
        if (refused is null) _taken++;
        return refused;
    }

    private async Task<List<(string Id, string Action)>> OfferedAsync()
    {
        var frame = await AgentAsync("surface.waitEvent", new JsonObject { ["surfaceId"] = "pictures", ["waitMs"] = 0, ["ack"] = new JsonArray() });
        return frame.GetProperty("result").GetProperty("events").EnumerateArray()
            .Select(e => (e.GetProperty("eventId").GetString()!, e.GetProperty("actionId").GetString()!)).ToList();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "pressed":
            case "pressedOnNewPage":
                return await PressAsync("ship") ?? Reply.Done();
            case "pressedAgain":
                foreach (var again in new[] { "ship", "change" })
                    if (await PressAsync(again) is not { Code: "answer-given" }) return Reply.Fault($"a second press of {again} was taken");
                return Reply.Done();
            case "changed":
            case "changedAfterHeard":
                return await PressAsync("change", change: true) ?? Reply.Done();
            case "sameAgainAfterHeard":
                return await PressAsync("ship", change: true) ?? Reply.Done();
            case "updated":
                return Rpc.Refusal(await AgentAsync("surface.update", new JsonObject { ["id"] = "pictures", ["state"] = "stale" })) ?? Reply.Done();
            case "newPage":
            case "newPageBeforeHeard":
                _version++;
                return await PostAsync() ?? Reply.Done();
            case "redrawn":
            case "redrawnAfterChange":
            case "postedAfterHeard":
                return await PostAsync() ?? Reply.Done();
            case "waitTakesOne":
            case "waitTakesTwo":
            {
                _taken = 0;
                var ids = new JsonArray([.. (await OfferedAsync()).Select(e => (JsonNode)e.Id)]);
                return Rpc.Refusal(await AgentAsync("surface.ack", new JsonObject { ["ids"] = ids })) ?? Reply.Done();
            }
            case "acked":
            {
                _taken = 0;
                var id = AnswerMail.IdOf((await OfferedAsync()).Single().Id);
                var acked = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.ack", new JsonObject { ["callerToken"] = _token, ["ids"] = new JsonArray(id) });
                return Rpc.Refusal(acked) ?? (acked.GetProperty("result").GetProperty("acked").GetInt32() == 1 ? Reply.Done() : Reply.Fault("the ack settled nothing"));
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Page")
            return Reply.Ok(_daemon.Surfaces.Store.Get(_agent, "pictures")?.Chosen?.ActionId switch
            {
                null => "Open", "ship" => "Ship", "change" => "Change", var other => $"Other({other})",
            });
        var offered = await OfferedAsync();
        var mailed = offered.Count(e => _daemon.Messages.Mailboxes.HoldsAnswer(e.Id));
        if (mailed != offered.Count) return Reply.Ok($"Other({offered.Count} offered, {mailed} mailed)");
        return Reply.Ok(offered.Count > _taken ? "Repeated" : offered.Count switch { 0 => "None", 1 => "One", 2 => "Two", var n => $"Other({n})" });
    }
}
