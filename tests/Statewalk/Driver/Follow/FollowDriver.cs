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
///   liveUpgradeFromOlder     the same over files without a record of conversations, as an older donor leaves them
///   send / readMail          msg.send from the peer to the holder; msg.recv as the holder
///   ask / askRound           notice.post {question} as the holder; question.ask bound to the holder's own pid
///   answer / dismiss         post.answer and post.dismiss from the window
///   hear                     notice.waitAction as the holder, or question.wait for a round; "dismissed" is an outcome too
///   scriptAsks / scriptEnds  question.ask from the holder's terminal, bound to another pid; that pid ends
///   claim                    msg.recv and surface.waitEvent naming each started agent (`as`) with the stranger's own token
///   fork                     the stranger's next command is `claude --resume &lt;id&gt; --fork-session`
/// The same acts by a role that may not (<see cref="ForbiddenAsync"/>): the peer reads mail `as` the holder and waits for its
/// question; the peer and the agent send post.answer and post.dismiss; the window waits as if it were the agent.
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
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _pids = new();
    private string? _post;
    private string? _scriptPost;
    private bool _heard;
    private Dictionary<string, (List<string> Mail, List<(string EventId, string Type)> Answers)>? _offers;

    private const int ScriptPid = 900;
    private static int PidOf(string agent) => 100 + Array.IndexOf(Agents, agent);

    public FollowDriver(string directory)
    {
        _directory = directory;
        _daemon = new ResumableDaemon(directory, _time, pids: _pids);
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
        _pids[PidOf(name)] = true;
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
        _offers = null;
        var inst = r.Instance!;
        if (r.Action is "send" or "ask" or "askRound" or "scriptAsks" or "hear" && Holder is null) return Reply.Refused("no-agent", "no agent runs the conversation");
        if (r.Action is "answer" or "dismiss" && _post is null) return Reply.Refused("unasked", "nothing was asked");
        if ((r.Action, r.Role) is ("answer" or "dismiss", not "user") or ("hear" or "readMail", not "agent")) return await ForbiddenAsync(r);
        switch (r.Action)
        {
            case "coldRestart":
            case "crashRecovery":
            case "liveUpgrade":
            case "liveUpgradeFromOlder":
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
                if (r.Action == "coldRestart") _pids.Clear();
                if (r.Action == "liveUpgradeFromOlder")
                {
                    await before.FlushRecordsAsync();
                    before.ForgetConversations();
                }
                var next = new ResumableDaemon(_directory, _time, settled: false, _pids);
                // Its sweep runs before it knows which terminals it will have: nothing may be closed on that.
                next.Questions.Sweep();
                Neighbours(next);
                if (r.Action != "coldRestart") foreach (var a in running) next.Run(Id(a), a, "claude");
                if (r.Action.StartsWith("liveUpgrade", StringComparison.Ordinal)) exported.AddRange(running.Select(a => before.Surfaces.Store.ExportOwner(Id(a))).OfType<BeagleTerm.SessionServer.LiveUpgrade.HandedSurfaceOwner>());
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
                _pids.TryRemove(PidOf(inst), out _);
                // The script ran in the holder's terminal.
                if (inst == Holder) _pids.TryRemove(ScriptPid, out _);
                // Its pid is gone a moment before the daemon hears that its terminal is.
                _daemon.Questions.Sweep();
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
            case "askRound":
            {
                var (id, refused) = await _daemon.AskRoundAsync(Id(Holder!), PidOf(Holder!));
                _post = id;
                return refused ?? Reply.Done();
            }
            case "scriptAsks":
            {
                _pids[ScriptPid] = false;
                var (id, refused) = await _daemon.AskRoundAsync(Id(Holder!), ScriptPid);
                _scriptPost = id;
                return refused ?? Reply.Done();
            }
            case "scriptEnds":
                _pids.TryRemove(ScriptPid, out _);
                _daemon.Questions.Sweep();
                return Reply.Done();
            case "dismiss":
            {
                var dismissed = Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.dismiss", new JsonObject { ["ids"] = new JsonArray(_post) }));
                await _daemon.Follow.Schedule();
                return dismissed ?? Reply.Done();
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
                var told = offered[0].Type == "dismissed" ? "dismissed" : "answered";
                string? heard;
                if (_daemon.Posts.Store.Get(_post!)?.Round is { } round)
                {
                    var state = await _daemon.RoundAsync(Id(Holder!), "question.wait", new JsonObject { ["id"] = round.RoundId, ["timeout"] = 0 });
                    heard = state.TryGetProperty("result", out var s) ? s.GetProperty("state").GetString() : state.ToString();
                }
                else
                {
                    var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.waitAction",
                        new JsonObject { ["callerToken"] = Token(Holder!), ["id"] = _post, ["timeoutMs"] = 1 });
                    heard = Rpc.Refusal(frame) is { } refused ? refused.Code : frame.GetProperty("result").TryGetProperty("answer", out _) ? "answered" : "nothing";
                }
                _heard = heard == told;
                return _heard ? Reply.Done() : Reply.Fault($"offered '{told}', heard '{heard}'");
            }
            case "claim":
            {
                foreach (var agent in Agents.Where(_started.Contains))
                foreach (var (handler, method) in new (RpcHandlerBase, string)[] { (_daemon.Messages, "msg.recv"), (_daemon.Surfaces, "surface.waitEvent") })
                {
                    var frame = await Rpc.CallAsync(handler, _daemon.NewPeer(), method,
                        new JsonObject { ["as"] = Id(agent), ["waitMs"] = 0, ["callerToken"] = Token("stranger") });
                    if (Rpc.Refusal(frame) is null) return Reply.Refused("accepted", $"{method} took the stranger for {agent}");
                }
                return Reply.Done();
            }
            case "fork":
                await _daemon.SpawnAsync(Id("stranger"), "stranger", "claude", "--resume", ResumableDaemon.Conversation, "--fork-session");
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>
    /// An act by a role that may not do it, sent as that role would: from its own connection, with its own token. The window
    /// has none, nor has the agent while none runs.
    /// </summary>
    private async Task<Reply> ForbiddenAsync(Request r)
    {
        var token = r.Role switch { "sender" => Token("peer"), "agent" when Holder is { } holder => Token(holder), _ => null };
        var (handler, method, args) = r.Action switch
        {
            "answer" => ((RpcHandlerBase)_daemon.Posts, "post.answer", _daemon.AnswerTo(_post!)),
            "dismiss" => (_daemon.Posts, "post.dismiss", new JsonObject { ["ids"] = new JsonArray(_post) }),
            "hear" => (_daemon.Posts, "notice.waitAction", new JsonObject { ["id"] = _post, ["timeoutMs"] = 1 }),
            _ => (_daemon.Messages, "msg.recv", new JsonObject { ["as"] = Id(r.Instance!) }),
        };
        if (token is not null) args["callerToken"] = token;
        var refused = Rpc.Refusal(await Rpc.CallAsync(handler, r.Role == "user" ? _daemon.Window : _daemon.NewPeer(), method, args));
        await _daemon.Follow.Schedule();
        return refused ?? Reply.Done();
    }

    /// <summary>Whoever runs and is offered anything, and what. Asked once after each step: every instance of the model is
    /// observed then, nothing happens in between, and all are held to the same answer.</summary>
    private async Task<Dictionary<string, (List<string> Mail, List<(string EventId, string Type)> Answers)>> OffersAsync()
    {
        var offers = new Dictionary<string, (List<string> Mail, List<(string EventId, string Type)> Answers)>(StringComparer.Ordinal);
        foreach (var name in Running.Append("stranger")) offers[name] = await _daemon.OfferedAsync(Id(name), Token(name));
        return offers;
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Daemon") return Reply.Ok("Serving");
        var offers = _offers ??= await OffersAsync();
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
            case "ScriptQuestion":
            {
                if (_scriptPost is null) return Reply.Ok("Unasked");
                var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.get", new JsonObject { ["id"] = _scriptPost });
                if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"post.get refused: {refused.Code}");
                var post = frame.GetProperty("result").GetProperty("post");
                var state = post.GetProperty("round").GetProperty("state").GetString();
                return Reply.Ok(state == "open" && post.GetProperty("answerable").GetBoolean() ? "Asked" : state == "owner-gone" ? "Over" : $"Other({state})");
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
                if (post.GetProperty("state").GetString() == "dismissed" && !waits)
                {
                    if (times == 1 && ours && offers[holder!].Answers is [{ Type: "dismissed" }]) return Reply.Ok("DismissalOffered");
                    if (times == 0) return Reply.Ok(_heard ? "DismissalHeard" : holder is null ? "DismissalKept" : "Other(dismissed, and the holder is not told)");
                }
                return Reply.Ok($"Other({post.GetProperty("state").GetString()}, awaits {awaits}, offered {times} to {string.Join(',', takers)}, " +
                    $"posted by {from}, held by {holder ?? "nobody"}, notice '{_daemon.Notice?.Title}')");
            }
        }
        return Reply.Unsupported($"no machine {machine}");
    }
}
