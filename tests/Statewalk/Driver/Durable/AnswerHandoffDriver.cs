using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Backlog;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/answer-handoff.kdl against <see cref="ResumableDaemon"/> and a <see cref="BacklogService"/> over the same directory, wired
/// as SessionServer wires them. a1 is the claude terminal the backlog started for the only item; a2 resumes its conversation.
///
/// Bindings:
///   restart / liveUpgrade    another daemon and another backlog over the same files, without the terminals or with them
///   resume / exits           `claude --resume &lt;id&gt;` in a new terminal; the terminal's program ends, and the backlog is told
///   ask / withdraw / hear    notice.post, post.withdraw and notice.waitAction as the agent
///   answer, answerGone       post.answer from the window; InTwoWindows: two at once, of which one is refused
///   …WhileTheDiskFills       the write that takes the answer off the posts' file fails (UnheardAnswers.Fault)
///   tryAgain                 it works again, and a pass runs; nobodyResumes: the clock past AnswerHandoff.ResumeWithin
///   starts                   the backlog's tick, whose Start keeps the prompt
/// Observed: post.get, surface.waitEvent as every agent that runs, and the backlog's items.
/// </summary>
sealed class AnswerHandoffDriver : IScenarioDriver
{
    public const string Fixture = "an-item-whose-agent-asks";
    private const string Project = "folder:/app";
    private static readonly string[] Agents = ["a1", "a2"];

    private readonly string _directory;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly List<string> _prompts = [];
    private readonly List<IDisposable> _ended = [];
    private ResumableDaemon _daemon;
    private BacklogService _backlog;
    private string _item = "";
    private string? _post;

    public AnswerHandoffDriver(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(Path.Combine(directory, "app"));
        (_daemon, _backlog) = NewDaemon(settled: true);
    }

    private (ResumableDaemon, BacklogService) NewDaemon(bool settled)
    {
        var daemon = new ResumableDaemon(_directory, _time, settled, postTime: _time);
        var backlog = new BacklogService(new BacklogStore(Path.Combine(_directory, "backlog.db")), _time, maxRunning: 2)
        {
            NudgeOnChange = false, InstanceId = Guid.NewGuid().ToString("N"), ProjectRoot = _ => Path.Combine(_directory, "app"),
            IsLive = pid => pid.StartsWith("next-", StringComparison.Ordinal) || daemon.IsLive(pid),
        };
        backlog.Start = (item, _, _, _) =>
        {
            _prompts.Add(item.Prompt);
            return Task.FromResult(BacklogStartResult.Started(_prompts.Count == 1 ? Id("a1") : "next-" + _tag));
        };
        daemon.Posts.Store.WorkOf = backlog.WorkOf;
        backlog.ConversationOf = daemon.Follow.ConversationRunBy;
        daemon.Follow.RunsConversation = backlog.Runs;
        daemon.Posts.Delivery.ProjectOf = (_, _) => (Project, "app");
        daemon.Posts.HandOn(daemon.Follow, daemon.Messages, backlog.CarriersOf, given => backlog.Carry(given, _ => BacklogAgents.Claude));
        return (daemon, backlog);
    }

    private string Id(string name) => $"sw-{name}-{_tag}";
    private string Token(string name) => ProcessTokens.Issue(Id(name));
    private string? Runs => Agents.FirstOrDefault(a => _daemon.IsLive(Id(a)));

    public async Task<Reply?> StartAsync()
    {
        await SpawnAsync("a1", "--session-id");
        _item = _backlog.Add(new BacklogService.AddRequest(Project, "app", BacklogAgents.Claude, "do it", "The task", null, BacklogPriority.Normal, null, null, null)).Item!.Id;
        await _backlog.TickAsync(CancellationToken.None);
        return _backlog.WorkOf(Id("a1"))?.ItemId == _item ? null : Reply.Fault("the fixture's item did not start");
    }

    private Task SpawnAsync(string name, string option)
    {
        _started.Add(name);
        return _daemon.SpawnAsync(Id(name), name, "claude", option, ResumableDaemon.Conversation);
    }

    public void Dispose()
    {
        foreach (var d in _ended) d.Dispose();
        _daemon.Dispose();
        _backlog.Dispose();
        foreach (var name in Agents) ProcessTokens.Revoke(Id(name));
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var token = Runs is { } agent ? Token(agent) : null;
        switch (r.Action)
        {
            case "restart" or "liveUpgrade":
            {
                var (before, running) = (_daemon, Runs);
                _time.Advance(TimeSpan.FromSeconds(1));
                before.Stop();
                before.Messages.Mailboxes.Freeze();
                _ended.Add(before);
                _ended.Add(_backlog);
                (_daemon, _backlog) = NewDaemon(settled: false);
                if (r.Action == "liveUpgrade" && running is not null)
                {
                    _daemon.Run(Id(running), running, "claude");
                    if (before.Surfaces.Store.ExportOwner(Id(running)) is { } owner) _daemon.Surfaces.Store.ImportOwner(owner);
                }
                else if (running is not null) _backlog.OnExited(Id(running), null);
                await _daemon.SettleAsync();
                return Reply.Done();
            }
            case "resume":
                _daemon.Posts.Store.Answers.Fault = null; // the disk was cleaned up meanwhile
                await SpawnAsync(r.Instance!, "--resume");
                return Reply.Done();
            case "exits":
                _time.Advance(TimeSpan.FromSeconds(1));
                if (!await _daemon.EndAsync(Id(r.Instance!))) return Reply.Fault($"{r.Instance} did not end");
                _backlog.OnExited(Id(r.Instance!), 0);
                return Reply.Done();
            case "ask":
            {
                var (id, refused) = await _daemon.AskAsync(token!);
                _post = id;
                return refused ?? Reply.Done();
            }
            case "withdraw":
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "post.withdraw", new JsonObject { ["callerToken"] = token, ["id"] = _post })) ?? Reply.Done();
            case "answer" or "answerGone":
                return await AnswerAsync();
            case "answerInTwoWindows":
            {
                var other = _daemon.NewPeer();
                other.Client.TryDeclareWindow();
                var both = await Task.WhenAll(
                    Task.Run(() => Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.answer", _daemon.AnswerTo(_post!))),
                    Task.Run(() => Rpc.CallAsync(_daemon.Posts, other, "post.answer", _daemon.AnswerTo(_post!))));
                await _daemon.Follow.Schedule();
                var refused = both.Select(f => Rpc.Refusal(f)?.Code).OfType<string>().ToList();
                return refused.Count == 1 ? Reply.Done() : Reply.Fault($"{refused.Count} of two answers were refused ({string.Join(',', refused)})");
            }
            case "answerWhileTheDiskFills":
                _daemon.Posts.Store.Answers.Fault = write => { if (write == "hand") throw new IOException("no space left"); };
                return await AnswerAsync();
            case "tryAgain":
                _daemon.Posts.Store.Answers.Fault = null;
                await _daemon.Follow.Schedule();
                return Reply.Done();
            case "nobodyResumes":
                _time.Advance(BeagleTerm.SessionServer.Posts.AnswerHandoff.ResumeWithin);
                await _daemon.Follow.Schedule();
                return Reply.Done();
            case "hear":
            {
                var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.NewPeer(), "notice.waitAction", new JsonObject { ["callerToken"] = token, ["id"] = _post, ["timeoutMs"] = 1 });
                return Rpc.Refusal(frame) ?? (frame.GetProperty("result").TryGetProperty("answer", out _) ? Reply.Done() : Reply.Fault("the wait returned no answer"));
            }
            case "starts":
                await _backlog.TickAsync(CancellationToken.None);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply> AnswerAsync()
    {
        var refused = Rpc.Refusal(await _daemon.AnswerAsync(_post!));
        await _daemon.Follow.Schedule();
        return refused ?? Reply.Done();
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Daemon": return Reply.Ok("Serving");
            case "Agent": return Reply.Ok(!_started.Contains(instance) ? "NotStarted" : _daemon.IsLive(Id(instance)) ? "Running" : "Ended");
            case "Item":
            {
                if (_backlog.List() is not [var item] || item.Id != _item) return Reply.Ok($"Other({_backlog.List().Count} items)");
                if (item.UserAnswers is null) return Reply.Ok("Without");
                if (item.UserAnswers.Count != 1) return Reply.Ok($"Other({item.UserAnswers.Count} answers)");
                if (item.State == BacklogStates.Queued) return Reply.Ok("Carrying");
                var told = _prompts[^1].Split("ANSWER (").Length - 1;
                return Reply.Ok(item.State == BacklogStates.Running && _prompts.Count == 2 && told == 1 && _prompts[^1].Contains("Ship it?") && _prompts[^1].Contains("\"Yes\" (yes)")
                    ? "Told" : $"Other({item.State}, {_prompts.Count} starts, told {told} times)");
            }
            case "Question":
            {
                if (_post is null) return Reply.Ok("Unasked");
                var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.get", new JsonObject { ["id"] = _post });
                if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"post.get refused: {refused.Code}");
                var post = frame.GetProperty("result").GetProperty("post");
                bool Says(string flag) => post.TryGetProperty(flag, out var v) && v.ValueKind == JsonValueKind.True;
                var offered = Runs is { } agent ? (await _daemon.OfferedAsync(Id(agent), Token(agent))).Answers.Count : 0;
                var answered = post.TryGetProperty("answer", out var a) && a.ValueKind == JsonValueKind.Object;
                if (!answered)
                    return Reply.Ok(post.GetProperty("state").GetString() != "open" ? "Withdrawn"
                        : !post.GetProperty("answerable").GetBoolean() ? "Other(open, and takes no answer)" : Says("handsOn") ? "AskedGone" : "Asked");
                var handed = post.TryGetProperty("handed", out var to) && to.ValueKind == JsonValueKind.Object ? to.GetProperty("itemId").GetString() : null;
                var has = _backlog.Store.Get(_item)?.UserAnswers?.Count(u => u.PostId == _post) ?? 0;
                return Reply.Ok((handed, Says("untaken"), offered, has) switch
                {
                    ({ } id, false, 0, 1) when id == _item => "Handed",
                    (null, true, 1, 0) => "Offered",
                    (null, true, 0, 0) => "Kept",
                    (null, true, 0, 1) => "HalfHanded",
                    (null, false, 0, 0) => "Heard",
                    var s => $"Other(handed {s.handed ?? "to nobody"}, untaken {s.Item2}, offered {s.offered}, on the item {s.has})",
                });
            }
        }
        return Reply.Unsupported($"no observation of {machine}");
    }
}
