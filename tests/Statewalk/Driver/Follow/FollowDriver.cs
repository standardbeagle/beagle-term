using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/follow-resumed-agent.kdl against <see cref="ResumableDaemon"/>: a1, a2 and a3 are claude terminals of one
/// conversation, "stranger" a claude of none, "peer" the terminal that sends the mail.
///
/// Bindings (docs/features/process-messaging.md, "An agent that is closed and resumed"):
///   resume / resumeSecond    a terminal started with `claude --resume &lt;id&gt;`; then the clock past the overlap that is
///                            not worth a word (ConversationFollow.SecondAfter)
///   exits / …ToSecond        the terminal's program ends
///   coldRestart              another daemon over the same files, with none of the terminals
///   crashRecovery            the same, which takes the running ones back before it is settled
///   liveUpgrade              the same in SessionServer.AdoptHandover's order, the donor frozen first
///   send / readMail          msg.send from the peer to the holder; msg.recv as the holder
///   ask / answer / hear      notice.post {question} as the holder; post.answer from the window; surface.ack as the holder
///   claim                    msg.recv and surface.waitEvent naming a1 (`as`) with the stranger's own token
///   fork                     the stranger's next command is `claude --resume &lt;id&gt; --fork-session`
/// The driver's own refusals: <c>not-offered</c> (nothing was there to hear or read), <c>no-agent</c>, <c>unasked</c>.
/// Observed: msg.recv {peek} and surface.waitEvent {waitMs: 0, ack: []} as every agent that runs, post.get, msg.status, and
/// the Inbox notice of the conversation.
/// </summary>
sealed class FollowDriver : IScenarioDriver
{
    public const string Fixture = "one-conversation-three-agents";
    private static readonly string[] Agents = ["a1", "a2", "a3"];

    private readonly string _directory;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _messages = new(StringComparer.Ordinal);
    private readonly List<ResumableDaemon> _ended = [];
    private ResumableDaemon _daemon;
    private string? _post;

    public FollowDriver(string directory)
    {
        _directory = directory;
        _daemon = new ResumableDaemon(directory, _time);
    }

    public async Task<Reply?> StartAsync()
    {
        Neighbours(_daemon);
        await StartAgentAsync("a1", "--session-id");
        return null;
    }

    private string Id(string name) => $"sw-{name}-{_tag}";

    private string Token(string name) => ProcessTokens.Issue(Id(name));

    private void Neighbours(ResumableDaemon daemon)
    {
        daemon.Run(Id("peer"), "peer", "bash");
        daemon.Run(Id("stranger"), "stranger", "claude");
    }

    private async Task StartAgentAsync(string name, string option)
    {
        _started.Add(name);
        await _daemon.SpawnAsync(Id(name), name, "claude", option, ResumableDaemon.Conversation);
        _time.Advance(ConversationFollow.SecondAfter);
        await _daemon.Follow.Schedule();
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        foreach (var name in Agents.Append("peer").Append("stranger")) ProcessTokens.Revoke(Id(name));
    }

    private List<string> Running => [.. Agents.Where(a => _daemon.IsLive(Id(a)))];

    /// <summary>The second one is the one the notice says was resumed; with nobody named, whoever runs holds.</summary>
    private string? Second => _daemon.Notice is { } n && n.Title.Contains("two terminals")
        ? Agents.FirstOrDefault(a => n.Body.Contains($"was resumed in terminal {_daemon.Messages.CurrentAddress(Id(a))} ", StringComparison.Ordinal)) : null;

    private string? Holder => Running.FirstOrDefault(a => a != Second);

    public async Task<Reply> PerformAsync(Request r)
    {
        var inst = r.Instance!;
        if (r.Action is "send" or "ask" or "hear" && Holder is null) return Reply.Refused("no-agent", "no agent runs the conversation");
        if (r.Action is "answer" && _post is null) return Reply.Refused("unasked", "nothing was asked");
        switch (r.Action)
        {
            case "coldRestart":
            case "crashRecovery":
            case "liveUpgrade":
            {
                var before = _daemon;
                var running = Running;
                var exported = new List<BeagleTerm.SessionServer.LiveUpgrade.HandedSurfaceOwner>();
                if (r.Action == "crashRecovery") await before.Follow.Schedule();
                else
                {
                    before.Stop();
                    before.Messages.Mailboxes.Freeze();
                }
                var next = new ResumableDaemon(_directory, _time, settled: false);
                Neighbours(next);
                if (r.Action != "coldRestart") foreach (var a in running) next.Run(Id(a), a, "claude");
                if (r.Action == "liveUpgrade") exported.AddRange(running.Select(a => before.Surfaces.Store.ExportOwner(Id(a))).OfType<BeagleTerm.SessionServer.LiveUpgrade.HandedSurfaceOwner>());
                _ended.Add(before);
                _daemon = next;
                foreach (var owner in exported) next.Surfaces.Store.ImportOwner(owner);
                await next.SettleAsync();
                _time.Advance(ConversationFollow.SecondAfter);
                await next.Follow.Schedule();
                return Reply.Done();
            }
            case "resume":
            case "resumeSecond":
                await StartAgentAsync(inst, "--resume");
                return Reply.Done();
            case "exits":
            case "exitsToSecond":
            case "secondExits":
                return await _daemon.EndAsync(Id(inst)) ? Reply.Done() : Reply.Fault($"{inst} did not end");
            case "readMail":
            {
                var second = inst == Second;
                var frame = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.recv", new JsonObject { ["callerToken"] = Token(inst) });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                // A second one may ask; what it gets is an empty mailbox.
                return second && frame.GetProperty("result").GetProperty("messages").GetArrayLength() == 0
                    ? Reply.Refused("not-offered", "its mailbox is empty") : Reply.Done();
            }
            case "send":
            {
                var frame = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.send",
                    new JsonObject { ["to"] = Id(Holder!), ["text"] = "statewalk " + inst, ["callerToken"] = Token("peer") });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _messages[inst] = frame.GetProperty("result").GetProperty("messageId").GetString()!;
                return Reply.Done();
            }
            case "ask":
            {
                var (id, refused) = await _daemon.AskAsync(Token(Holder!));
                _post = id;
                return refused ?? Reply.Done();
            }
            case "answer":
            {
                var answered = Rpc.Refusal(await _daemon.AnswerAsync(_post!));
                await _daemon.Follow.Schedule();
                return answered ?? Reply.Done();
            }
            case "hear":
            {
                var offered = (await _daemon.OfferedAsync(Id(Holder!), Token(Holder!))).Answers;
                if (offered.Count != 1) return Reply.Refused("not-offered", $"{offered.Count} answers on offer");
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.NewPeer(), "surface.ack",
                    new JsonObject { ["callerToken"] = Token(Holder!), ["ids"] = new JsonArray(offered[0].EventId) })) ?? Reply.Done();
            }
            case "claim":
            {
                foreach (var (handler, method) in new (RpcHandlerBase, string)[] { (_daemon.Messages, "msg.recv"), (_daemon.Surfaces, "surface.waitEvent") })
                {
                    var frame = await Rpc.CallAsync(handler, _daemon.NewPeer(), method,
                        new JsonObject { ["as"] = Id("a1"), ["waitMs"] = 0, ["callerToken"] = Token("stranger") });
                    if (Rpc.Refusal(frame) is null) return Reply.Refused("accepted", $"{method} took the stranger for a1");
                }
                return Reply.Done();
            }
            case "fork":
                await _daemon.SpawnAsync(Id("stranger"), "stranger", "claude", "--resume", ResumableDaemon.Conversation, "--fork-session");
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Daemon") return Reply.Ok("Serving");
        // Whoever runs and is offered anything, and what.
        var offers = new Dictionary<string, (List<string> Mail, List<(string EventId, string Choice)> Answers)>(StringComparer.Ordinal);
        foreach (var name in Running.Append("stranger")) offers[name] = await _daemon.OfferedAsync(Id(name), Token(name));
        var holder = Holder;
        switch (machine)
        {
            case "Stranger":
                return Reply.Ok(offers["stranger"] is { Mail.Count: 0, Answers.Count: 0 } ? "WithNothing" : "Other(offered something)");
            case "Agent":
                if (!_started.Contains(instance)) return Reply.Ok("NotStarted");
                if (!offers.TryGetValue(instance, out var mine)) return Reply.Ok("Ended");
                if (instance == holder) return Reply.Ok("Holding");
                return Reply.Ok(instance != Second ? "Other(neither holds nor said to be second)"
                    : mine.Mail.Count + mine.Answers.Count > 0 ? "Other(second, and offered something)" : "Second");
            case "Mail":
            {
                if (!_messages.TryGetValue(instance, out var id)) return Reply.Ok("Unsent");
                var takers = offers.Where(o => o.Value.Mail.Contains("statewalk " + instance)).Select(o => o.Key).ToList();
                var times = offers.Values.Sum(o => o.Mail.Count(t => t == "statewalk " + instance));
                var status = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.status",
                    new JsonObject { ["ids"] = new JsonArray(id), ["callerToken"] = Token("peer") });
                var state = status.GetProperty("result").GetProperty("messages")[0].GetProperty("state").GetString();
                if (times == 1 && holder is not null && takers[0] == holder && state == "queued")
                {
                    var order = offers[holder].Mail.Where(t => t.StartsWith("statewalk ", StringComparison.Ordinal)).Select(t => t["statewalk ".Length..]).ToList();
                    return Reply.Ok(order.SequenceEqual(_messages.Keys.Where(order.Contains)) ? "Offered" : $"Other(out of order: {string.Join(',', order)})");
                }
                if (times == 0 && holder is null && state == "queued" && _daemon.Notice?.Title.Contains("message") == true) return Reply.Ok("Kept");
                if (times == 0 && state == "read") return Reply.Ok("Read");
                return Reply.Ok($"Other({state}, offered to {string.Join(',', takers)}, held by {holder ?? "nobody"}, notice '{_daemon.Notice?.Title}')");
            }
            case "Question":
            {
                if (_post is null) return Reply.Ok("Unasked");
                var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.get", new JsonObject { ["id"] = _post });
                if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"post.get refused: {refused.Code}");
                var post = frame.GetProperty("result").GetProperty("post");
                var open = post.GetProperty("state").GetString() == "open" && post.GetProperty("answerable").GetBoolean();
                var awaits = post.TryGetProperty("awaitsResume", out var w) && w.ValueKind == JsonValueKind.True;
                var from = post.GetProperty("from").GetProperty("processId").GetString();
                var takers = offers.Where(o => o.Value.Answers.Count > 0).Select(o => o.Key).ToList();
                var times = offers.Values.Sum(o => o.Answers.Count);
                var waits = _daemon.Notice?.Title.Contains("answer") == true;
                var ours = holder is not null && from == Id(holder);
                if (open && _daemon.ShownAwaiting(_post) is { } shown && shown != awaits)
                    return Reply.Ok($"Other(awaits {awaits}, and an open window was told {shown})");
                if (open && !awaits && ours && times == 0) return Reply.Ok("Open");
                if (open && awaits && holder is null && times == 0) return Reply.Ok("OpenKept");
                if (post.GetProperty("state").GetString() == "answered")
                {
                    if (times == 1 && ours && takers[0] == holder) return Reply.Ok("AnswerOffered");
                    if (times == 0 && holder is null && waits) return Reply.Ok("AnswerKept");
                    if (times == 0 && !waits) return Reply.Ok("Heard");
                }
                return Reply.Ok($"Other({post.GetProperty("state").GetString()}, awaits {awaits}, offered {times} to {string.Join(',', takers)}, " +
                    $"posted by {from}, held by {holder ?? "nobody"}, notice '{_daemon.Notice?.Title}')");
            }
        }
        return Reply.Unsupported($"no machine {machine}");
    }
}
