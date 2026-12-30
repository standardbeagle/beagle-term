using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-late-read.kdl against a ChatQueueService that starts while another program holds a chat's queue file. An earlier one
/// wrote that file. The agent is in a turn all the time, so nothing is sent.
///
/// Bindings:
///   type, type-while-unread          the queue's op add
///   read-late                        the file is let go, and the clock runs until the server has read it
///   restart                          AdoptAsync, as a restart of the chat calls it
///   close                            ForgetAsync, while the server is in the middle of reading the file
/// </summary>
sealed class ChatQueueLateReadDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-queue-file-is-held-at-start";

    private const string First = "chat", Second = "chat-again", Earlier = "typed yesterday", Typed = "typed today";

    private readonly QueueFiles _files = new(root);
    private readonly ManualResetEventSlim _read = new(true);
    private readonly SeamControl _seams = new();
    private QueueServer _server = null!;
    private string _chat = First;
    private bool _closed;
    private volatile bool _reading;

    public async Task<Reply?> StartAsync()
    {
        using (var before = new QueueServer(root)) await before.Queue.ApplyAsync(First, "add", Earlier, null);
        _server = new QueueServer(root, heldChat: First);
        return _server.Lists(First, Earlier) ? Reply.Fault("the held file was read") : null;
    }

    public void Dispose()
    {
        _read.Set();
        _seams.Dispose();
        _server?.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "type" or "type-while-unread":
                await _server.Queue.ApplyAsync(_chat, "add", Typed, null);
                return Reply.Done();
            case "restart":
                await _server.Queue.AdoptAsync(Second, First, contextRestored: true);
                _chat = Second;
                return Reply.Done();
            case "read-late":
                _server.LetGo();
                if (_closed || Shown(Earlier))
                {
                    _server.Clock.Advance(TimeSpan.FromMinutes(5));
                    return Reply.Refused("nothing-to-read", "the server has no file left to read");
                }
                return await _server.LaterAsync(() => _server.Lists(_chat, Earlier) && !_server.Queue.IsBehindForTests(_chat))
                    ? Reply.Done() : Reply.Refused("not-read", "the file is free, and its prompts are not in the chat");
            case "close": return await CloseAsync();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply> CloseAsync()
    {
        _read.Reset();
        _server.Opening = () => { _reading = true; _seams.Hold(_read, "the read of the queue file"); };
        _server.LetGo();
        if (!await _server.LaterAsync(() => _reading)) return Reply.Refused("not-tried-again", "the server does not try the file again");
        var closing = _server.Queue.ForgetAsync(_chat);
        _read.Set();
        await closing.WaitAsync(Waits.Bound);
        _closed = true;
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Earlier" => EarlierState(),
        "Typed" => TypedState(),
        "Chat" => Reply.Ok(_closed ? "Closed" : _chat == First ? "Recovered" : "Restarted"),
        "FormerId" => Reply.Ok(!_closed && _chat == Second && _server.Queue.MayHave(Second) ? "Remembered" : "NotNeeded"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private bool Shown(string prompt) => _server.Lists(First, prompt) || _server.Lists(Second, prompt);

    private Reply EarlierState()
    {
        var files = _files.All();
        if (Shown(Earlier)) return Reply.Ok(files is [var one] && one.Chat == _chat && one.Lists(Earlier) ? "Listed" : "in the chat's queue only");
        // A closed chat's file goes with it.
        return Reply.Ok(files.Any(f => f.Lists(Earlier)) != _closed ? "Unread" : _closed ? "still in a file" : "lost");
    }

    private Reply TypedState()
    {
        var written = _files.All().Find(f => f.Lists(Typed));
        if (!Shown(Typed)) return Reply.Ok(written is not null ? "in a file only" : "None");
        if (written is not null && written.Lists(Earlier))
            return Reply.Ok(written.Items.FindIndex(i => i.Text == Earlier) < written.Items.FindIndex(i => i.Text == Typed) ? "Saved" : "in front of the earlier ones");
        return Reply.Ok(_server.Queue.Snapshot(_chat).SaveProblem == ChatQueueService.UnreadProblem ? "Unsaved" : "not saved, and nothing says so");
    }
}
