using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/follow-answer-race.kdl: the window's post.answer parked at <c>post.answer.addressed</c>, which is after it read who
/// asked, while `claude --resume` starts in a new terminal and the question becomes that one's.
/// Observed: post.get's poster, and surface.waitEvent {waitMs: 0, ack: []} as the resumed agent.
/// </summary>
sealed class FollowAnswerDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-question-of-an-ended-agent";
    private const string Actor = "answer";

    private readonly SeamControl _seams = new();
    private readonly ResumableDaemon _daemon = new(directory, new FakeTimeProvider(DateTimeOffset.UtcNow));
    private readonly string _old = "sw-old-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _new = "sw-new-" + Guid.NewGuid().ToString("N")[..8];
    private string _post = "";
    private Flight? _answer;

    public async Task<Reply?> StartAsync()
    {
        _seams.Arm(Actor, "post.answer.addressed");
        await _daemon.SpawnAsync(_old, "old", "claude", "--session-id", ResumableDaemon.Conversation);
        var (id, refused) = await _daemon.AskAsync(ProcessTokens.Issue(_old));
        if (id is null) return Reply.Fault($"the question was refused: {refused!.Code}");
        _post = id;
        return await _daemon.EndAsync(_old) ? null : Reply.Fault("the agent that asked did not end");
    }

    public void Dispose()
    {
        _seams.Dispose();
        _daemon.Dispose();
        ProcessTokens.Revoke(_old);
        ProcessTokens.Revoke(_new);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "follow":
                await _daemon.SpawnAsync(_new, "new", "claude", "--resume", ResumableDaemon.Conversation);
                return Reply.Done();
            case "addressed":
                _answer = Flight.Send(Actor, _daemon.Posts, _daemon.Window, "post.answer", ResumableDaemon.AnswerOf(_post));
                return await _seams.UntilParkedAsync(Actor, "post.answer.addressed") ? Reply.Done() : Reply.Fault("the answer never read who asked");
            case "save":
            case "saveMoved":
                if (!_seams.Go(Actor)) return Reply.Fault("the answer is not parked");
                await _answer!.Reply.WaitAsync(TimeSpan.FromSeconds(20));
                return _answer.Outcome is "" ? Reply.Done() : Reply.Refused(_answer.Outcome ?? "unanswered", "post.answer was refused");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var poster = _daemon.Posts.Store.Get(_post)!.From.ProcessId;
        if (machine == "Follow") return Reply.Ok(poster == _new ? "Followed" : poster == _old ? "Waiting" : "Other");
        if (_answer is null) return Reply.Ok("Unsent");
        if (_seams.ParkedAt(Actor) is not null) return Reply.Ok("Addressed");
        if (!_daemon.IsLive(_new)) return Reply.Ok(_daemon.Follow.AwaitsResume(_old) && _daemon.Posts.Store.WaitingOf(_old)?.Answers.Count == 1 ? "Saved" : "Stranded");
        return Reply.Ok((await _daemon.OfferedAsync(_new, ProcessTokens.Issue(_new))).Answers.Count switch { 1 => "Offered", 0 => "Stranded", _ => "Other(more than once)" });
    }
}

/// <summary>
/// models/follow-recovery-race.kdl: a daemon over the files of one that died, not settled yet, in which `claude --resume`
/// starts. <c>takenBack</c> gives it the first agent's terminal and then settles it; <c>notThere</c> settles it without.
/// Observed: msg.recv {peek} as each agent that runs, and the Inbox notice.
/// </summary>
sealed class FollowRecoveryDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "daemon-taking-terminals-back";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly string _first = "sw-first-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _new = "sw-new-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _peer = "sw-peer-" + Guid.NewGuid().ToString("N")[..8];
    private ResumableDaemon? _dead;
    private ResumableDaemon _daemon = null!;
    private string _recovery = "Unsettled";

    public async Task<Reply?> StartAsync()
    {
        _dead = new ResumableDaemon(directory, _time);
        _dead.Run(_peer, "peer", "bash");
        await _dead.SpawnAsync(_first, "first", "claude", "--session-id", ResumableDaemon.Conversation);
        var sent = await Rpc.CallAsync(_dead.Messages, _dead.NewPeer(), "msg.send",
            new JsonObject { ["to"] = _first, ["text"] = "statewalk", ["callerToken"] = ProcessTokens.Issue(_peer) });
        if (Rpc.Refusal(sent) is { } refused) return Reply.Fault($"msg.send refused: {refused.Code}");
        _daemon = new ResumableDaemon(directory, _time, settled: false);
        return null;
    }

    public void Dispose()
    {
        _dead?.Dispose();
        _daemon?.Dispose();
        foreach (var id in new[] { _first, _new, _peer }) ProcessTokens.Revoke(id);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "resumeEarly":
            case "resumeLate":
                await _daemon.SpawnAsync(_new, "new", "claude", "--resume", ResumableDaemon.Conversation);
                break;
            case "takenBack":
                _daemon.Run(_first, "first", "claude");
                await _daemon.SettleAsync();
                _recovery = "Back";
                break;
            case "notThere":
                await _daemon.SettleAsync();
                _recovery = "Gone";
                break;
            default:
                return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        _time.Advance(ConversationFollow.SecondAfter);
        await _daemon.Follow.Schedule();
        return Reply.Done();
    }

    private async Task<int> OfferedAsync(string id) => !_daemon.IsLive(id) ? 0
        : (await _daemon.OfferedAsync(id, ProcessTokens.Issue(id))).Mail.Count(t => t == "statewalk");

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Recovery") return Reply.Ok(_recovery);
        var (first, resumed) = (await OfferedAsync(_first), await OfferedAsync(_new));
        if (machine == "Mail")
            return Reply.Ok((first, resumed) switch { (0, 0) => "OnDisk", (1, 0) => "WithFirst", (0, 1) => "WithResumed", var o => $"Other({o})" });
        if (!_daemon.IsLive(_new)) return Reply.Ok("NotStarted");
        if (resumed > 0) return Reply.Ok("Holding");
        return Reply.Ok(_daemon.Notice?.Title.Contains("two terminals") == true ? "Second" : "Undecided");
    }
}

/// <summary>
/// models/follow-clear-race.kdl: a terminal with one unread message reports another conversation (its resume record, as `/clear`
/// makes the hook write it), with the pass that starts held where it asks whether the daemon is settled.
/// Observed: msg.recv {peek} as each agent that runs; for a terminal that ended, what its mailbox still holds for it.
/// </summary>
sealed class FollowClearDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-terminal-that-went-on";
    private const string Next = "7c1e9a52-0b3d-4f68-9e21-5a4b3c2d1e0f";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly ResumableDaemon _daemon = new(directory, new FakeTimeProvider(DateTimeOffset.UtcNow));
    private readonly string _id = "sw-went-on-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _new = "sw-new-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _peer = "sw-peer-" + Guid.NewGuid().ToString("N")[..8];
    private readonly SeamControl _seams = new();
    private readonly ManualResetEventSlim _go = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _pass = "Idle";

    public async Task<Reply?> StartAsync()
    {
        _daemon.Run(_peer, "peer", "bash");
        await _daemon.SpawnAsync(_id, "agent", "claude", "--session-id", ResumableDaemon.Conversation);
        var sent = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.send",
            new JsonObject { ["to"] = _id, ["text"] = "statewalk", ["callerToken"] = ProcessTokens.Issue(_peer) });
        return Rpc.Refusal(sent) is { } refused ? Reply.Fault($"msg.send refused: {refused.Code}") : null;
    }

    public void Dispose()
    {
        _go.Set();
        _seams.Dispose();
        _daemon.Dispose();
        foreach (var id in new[] { _id, _new, _peer }) ProcessTokens.Revoke(id);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "cleared":
                _daemon.Follow.Settled = () =>
                {
                    _held.TrySetResult();
                    _seams.Hold(_go, "the follow pass");
                    return true;
                };
                _daemon.Record(_id, "claude", "--resume", Next);
                await _held.Task.WaitAsync(Bound);
                _pass = "Running";
                return Reply.Done();
            case "passEnds":
                _go.Set();
                await _daemon.Follow.Schedule();
                _pass = "Done";
                return Reply.Done();
            case "endsFirst":
            case "endsAfter":
                return await _daemon.EndAsync(_id, pass: r.Action == "endsAfter") ? Reply.Done() : Reply.Fault("the terminal did not end");
            case "resume":
                await _daemon.SpawnAsync(_new, "new", "claude", "--resume", Next);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<bool> OfferedAsync(string id) =>
        (await _daemon.OfferedAsync(id, ProcessTokens.Issue(id))).Mail.Count(t => t == "statewalk") == 1;

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Pass") return Reply.Ok(_pass);
        var (runs, resumed) = (_daemon.IsLive(_id), _daemon.IsLive(_new));
        if (machine == "Terminal") return Reply.Ok(resumed ? "Resumed" : runs ? "Runs" : "Ended");
        if (runs) return Reply.Ok(await OfferedAsync(_id) ? "WithTerminal" : "Dropped");
        if (resumed) return Reply.Ok(await OfferedAsync(_new) ? "WithResumed" : "Dropped");
        return Reply.Ok(_daemon.Messages.Mailboxes.WaitingFor(_id) == 1 ? "Kept" : "Dropped");
    }
}
