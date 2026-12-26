using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/handover-requests-race.kdl: the daemon that hands over and its successor, both alive, over one file
/// (<see cref="DaemonOverFiles"/>). The successor opens its stores as it starts; it has no terminals until it adopts.
///
/// Bindings: close = <c>HandoverGate.CloseAsync</c>; describe = what SessionServer.UpgradeCoreAsync does once it is done
/// (the surfaces exported, the mailboxes frozen); adopt = SessionServer.AdoptHandover's order on the second daemon, then
/// <c>HandoverGate.PassOn</c>; giveUp = the first daemon's thaw and <c>HandoverGate.Reopen</c>. A request goes through the
/// gate as SessionServer.DispatchAsync sends it, its passing on being the same request to the second daemon (the socket
/// between them is LiveUpgradeRequestTests'). One parked at <c>handover.admitted</c> has been let in and has not started. Observed on the daemon that serves: msg.recv {peek: true} for the
/// acknowledgement and the message, post.get for the answer.
/// </summary>
sealed class HandoverRequestsDriver : IScenarioDriver
{
    public const string Fixture = "two-daemons-one-file";
    private const string Surface = "plan";

    private readonly SeamControl _seams = new();
    private readonly HandoverGate _gate = new();
    private Task<IReadOnlyList<string>> _closing = Task.FromResult<IReadOnlyList<string>>([]);
    private readonly string _lead = "sw-lead-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _mate = "sw-mate-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _leadToken;
    private readonly string _mateToken;
    private readonly DaemonOverFiles _first;
    private readonly DaemonOverFiles _second;
    private readonly Dictionary<string, Task<JsonElement>> _requests = new(StringComparer.Ordinal);
    private string _seed = "";
    private string _post = "";
    private string _state = "Serving";
    private HandedSurfaceOwner? _handed;

    public HandoverRequestsDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = new PostsFile(directory);
        _leadToken = ProcessTokens.Issue(_lead);
        _mateToken = ProcessTokens.Issue(_mate);
        _first = new DaemonOverFiles(file.Path);
        _first.Terminal(_lead, "bash");
        _first.Terminal(_mate, "claude");
        _second = new DaemonOverFiles(file.Path);
    }

    public void Dispose()
    {
        _seams.Dispose();
        _first.Dispose();
        _second.Dispose();
        ProcessTokens.Revoke(_lead);
        ProcessTokens.Revoke(_mate);
    }

    private DaemonOverFiles Serving => _state == "Adopted" ? _second : _first;

    /// <summary>The mate has a message to acknowledge and a question that waits for the user.</summary>
    public async Task<Reply?> StartAsync()
    {
        var sent = await SendAsync(_first, "send", "seed");
        if (Rpc.Refusal(sent) is { } refused) return Reply.Fault($"msg.send refused: {refused.Code}");
        _seed = sent.GetProperty("result").GetProperty("messageId").GetString()!;
        var cli = _first.NewPeer();
        foreach (var (method, args) in new (string, JsonObject)[]
        {
            ("surface.post", new()
            {
                ["callerToken"] = _mateToken, ["id"] = Surface, ["kind"] = "markdown", ["title"] = "Plan", ["carrier"] = "mcp",
                ["data"] = new JsonObject { ["markdown"] = "Go?" },
                ["actions"] = new JsonArray(new JsonObject { ["id"] = "approve", ["label"] = "Approve" }),
            }),
            ("surface.waitEvent", new() { ["callerToken"] = _mateToken, ["surfaceId"] = Surface, ["waitMs"] = 1, ["ack"] = new JsonArray() }),
        })
            if (Rpc.Refusal(await Rpc.CallAsync(_first.Surfaces, cli, method, args)) is { } no) return Reply.Fault($"{method} refused: {no.Code}");
        var posts = await Rpc.CallAsync(_first.Posts, _first.Window, "post.list", new JsonObject { ["all"] = true });
        _post = posts.GetProperty("result").GetProperty("posts")[0].GetProperty("id").GetString()!;
        return null;
    }

    private Task<JsonElement> SendAsync(DaemonOverFiles daemon, string request, string text = "during") => request switch
    {
        "ack" => Rpc.CallAsync(daemon.Messages, daemon.NewPeer(), "msg.ack",
            new JsonObject { ["ids"] = new JsonArray(_seed), ["callerToken"] = _mateToken }),
        "answer" => Rpc.CallAsync(daemon.Posts, daemon.Window, "post.answer", new JsonObject { ["id"] = _post, ["actionId"] = "approve" }),
        _ => Rpc.CallAsync(daemon.Messages, daemon.NewPeer(), "msg.send",
            new JsonObject { ["to"] = _mate, ["text"] = text, ["callerToken"] = _leadToken }),
    };

    /// <summary>The request as the first daemon takes it: through the gate, under the rule its method has.</summary>
    private async Task<JsonElement> TakeAsync(string request)
    {
        var method = request switch { "ack" => "msg.ack", "answer" => "post.answer", _ => "msg.send" };
        JsonElement frame = default;
        await _gate.RunAsync(HandoverPolicy.RuleFor(method, null), method,
            async () => frame = await SendAsync(_first, request),
            async () => frame = await SendAsync(_second, request));
        return frame;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var waiting = _requests.Where(q => !q.Value.IsCompleted && _seams.ParkedAt(q.Key) is null).Select(q => q.Value).ToArray();
        switch (r.Action)
        {
            case "close":
                // Closed from the moment it is asked; done when the requests under way are.
                _closing = _gate.CloseAsync(TimeSpan.FromSeconds(20));
                _state = "Closing";
                return Reply.Done();
            case "describe":
                if (await _closing is { Count: > 0 } busy) return Reply.Fault("still under way: " + string.Join(", ", busy));
                _handed = _first.Surfaces.Store.ExportOwner(_mate);
                _first.Messages.Mailboxes.Freeze();
                _state = "Described";
                return Reply.Done();
            case "adopt":
                _second.Terminal(_lead, "bash");
                _second.Terminal(_mate, "claude");
                _second.Posts.Store.Reload();
                if (_handed is not null) _second.Surfaces.Store.ImportOwner(_handed);
                _second.Messages.OnProcessesAdopted();
                _gate.PassOn();
                _state = "Adopted";
                return await AnsweredAsync(waiting);
            case "giveUp":
                _first.Messages.Mailboxes.Thaw();
                _gate.Reopen();
                _state = "Serving";
                return await AnsweredAsync(waiting);
            case "send":
            case "sendDuring":
            case "sendAfter":
            {
                var actor = r.Instance!;
                if (r.Action == "send") _seams.Arm(actor, "handover.admitted");
                var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _requests[actor] = reply.Task;
                _ = SeamControl.Start(actor, async () =>
                {
                    try { reply.TrySetResult(await TakeAsync(actor)); }
                    catch (Exception ex) { reply.TrySetException(ex); }
                });
                if (r.Action == "sendAfter") return await AnsweredAsync(reply.Task);
                if (r.Action == "sendDuring") await _seams.SettleAsync(actor, reply.Task);
                else await _seams.ParkedOrEndedAsync(actor, reply.Task);
                return Reply.Done();
            }
            case "finish":
                return _seams.Go(r.Instance!) ? await AnsweredAsync(_requests[r.Instance!]) : Reply.Fault($"{r.Instance} was not under way");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private static async Task<Reply> AnsweredAsync(params Task<JsonElement>[] requests)
    {
        try { await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException) { /* what is observed then says so */ }
        return Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Handover") return Reply.Ok(_state);
        if (!_requests.TryGetValue(instance, out var request)) return Reply.Ok("Unsent");
        if (_seams.ParkedAt(instance) is not null) return Reply.Ok("Running");
        if (!request.IsCompleted) return Reply.Ok(await HasAsync(_first, instance, null) ? "DoneUnanswered" : "Waiting");
        var frame = await request;
        if (Rpc.Refusal(frame) is { } refused) return Reply.Ok($"Refused({refused.Code})");
        string? id = null;
        if (instance == "send")
        {
            var result = frame.GetProperty("result");
            var delivery = result.GetProperty("results")[0];
            if (!delivery.GetProperty("delivered").GetBoolean()) return Reply.Ok($"NotDelivered({delivery.GetProperty("reason").GetString()})");
            id = result.GetProperty("messageId").GetString();
        }
        return Reply.Ok(await HasAsync(Serving, instance, id) ? "Done" : "Lost");
    }

    /// <summary>Whether <paramref name="daemon"/> has what the request did.</summary>
    private async Task<bool> HasAsync(DaemonOverFiles daemon, string request, string? messageId)
    {
        if (request == "answer")
        {
            var post = await Rpc.CallAsync(daemon.Posts, daemon.Window, "post.get", new JsonObject { ["id"] = _post });
            return post.GetProperty("result").GetProperty("post").GetProperty("state").GetString() != "open";
        }
        var read = await Rpc.CallAsync(daemon.Messages, daemon.NewPeer(), "msg.recv", new JsonObject { ["peek"] = true, ["callerToken"] = _mateToken });
        var messages = read.GetProperty("result").GetProperty("messages").EnumerateArray().ToList();
        return request == "ack"
            ? messages.All(m => m.GetProperty("messageId").GetString() != _seed)
            : messages.Any(m => messageId is null ? m.GetProperty("text").GetString() == "during" : m.GetProperty("messageId").GetString() == messageId);
    }
}
