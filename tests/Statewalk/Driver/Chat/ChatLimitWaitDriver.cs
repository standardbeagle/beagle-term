using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-limit-wait.kdl against a ChatQueueService and the next one over the same files, with a clock of the driver's. The message was
/// refused by a limit that ends in an hour.
///
/// Bindings:
///   choose, take-back        the op limitWait, as the note's buttons send it
///   ends, ends-chosen        the clock passes the end in the steps in which the queue looks at it
///   end                      the server is left alone, as after a crash: its clock stands still
///   ends-unseen              the next server's clock starts after the end
///   start, start-late(-…)    the next ChatQueueService and AdoptAsync; then the clock goes on by one look
///   continue                 the op resume
/// The driver's own: the choice after the message went is the last one seen, as nothing shows it any more.
/// </summary>
sealed class ChatLimitWaitDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-whose-limit-is-reached";

    private const string Message = "the refused message";

    private readonly List<QueueServer> _servers = [];
    private string _chat = "chat-1", _choice = "None";
    private bool _down, _unseen, _continued;
    private DateTimeOffset _until;

    private QueueServer Server => _servers[^1];
    private ChatQueueSnapshot Shown => Server.Queue.Snapshot(_chat);

    public async Task<Reply?> StartAsync()
    {
        _servers.Add(new QueueServer(root));
        _until = Server.Clock.GetUtcNow() + TimeSpan.FromHours(1);
        await Server.RefusesAsync(_chat, Message, ChatQueuePauses.LimitReached, _until);
        return null;
    }

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "choose" or "take-back":
                await Server.Queue.ApplyAsync(_chat, "limitWait", r.Action == "choose" ? "on" : "off", null);
                return Reply.Done();
            case "ends" or "ends-chosen":
                return await PassAsync() ? Reply.Done() : Reply.Fault("the queue did not see the limit's end");
            case "end":
                _down = true;
                return Reply.Done();
            case "ends-unseen":
                _unseen = true;
                return Reply.Done();
            case "start" or "start-late" or "start-late-chosen":
                _servers.Add(new QueueServer(root, now: _unseen ? _until + TimeSpan.FromHours(1) : Server.Clock.GetUtcNow()));
                _down = false;
                Server.Agent.Idle["chat-2"] = 0;
                await Server.Queue.AdoptAsync("chat-2", _chat, contextRestored: true);
                _chat = "chat-2";
                if (_unseen && !await PassAsync()) return Reply.Fault("the next server did not see the limit's end");
                _unseen = false;
                return Reply.Done();
            case "continue":
                await Server.Queue.ApplyAsync(_chat, "resume", null, null);
                _continued = true;
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>The clock goes on until the queue does not wait for the limit any more. It was right to wait until the end.</summary>
    private async Task<bool> PassAsync()
    {
        while (Server.Clock.GetUtcNow() + ChatQueueService.LimitLook < _until)
        {
            Server.Clock.Advance(ChatQueueService.LimitLook);
            if (Limit() != "Holds") return false;
        }
        if (!await Server.LaterAsync(() => Limit() != "Holds")) return false;
        // The queue is shown as going on before its message has gone. An op waits its turn behind that; this one has nothing to take back.
        await Server.Queue.ApplyAsync(_chat, "limitWait", "off", null);
        return true;
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Limit" => Reply.Ok(_unseen ? "OverUnseen" : Limit()),
        "Choice" => Reply.Ok(Choice()),
        "Server" => Reply.Ok(_down ? "Down" : _servers.Count == 1 ? "First" : "Next"),
        "Message" => Reply.Ok(MessageState()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string Limit() => Shown switch
    {
        { Refusal: { } waits } => waits["why"] as string == "limit" && waits["until"] as long? == _until.ToUnixTimeMilliseconds() ? "Holds" : "another wait",
        { Paused: ChatQueuePauses.LimitOver } => "SaysOver",
        { Paused: null } => "Gone",
        var other => other.Paused!,
    };

    private string Choice()
    {
        if (Shown.Refusal is { } waits) _choice = waits["goesOn"] is true ? "GoesOn" : "None";
        return _choice;
    }

    private string MessageState() => _servers.Sum(s => s.Agent.Given(Message)) switch
    {
        0 => Server.Lists(_chat, Message) ? "Kept" : "lost",
        1 => _continued ? "Continued" : "Sent",
        _ => "sent twice",
    };
}
