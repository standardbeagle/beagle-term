using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-save.kdl against a ChatQueueService over real files, and the next one over the same files. The chat has two queued
/// prompts, so its file stays when the first is sent; the model's prompt is the first. The agent is in a turn until a step ends that.
///
/// Bindings:
///   fill, …-not-written        a folder is where the next version of the chat's queue file is written, until a step says that a write works
///   change-not-written         the user queues one more prompt
///   restart-chat-not-written   AdoptAsync under a new id, as a restart of the chat calls it
///   old-file-held              the next try at saving, with the delete of the old file refused at chat.queue.copied, just before it
///   write-again(-and-send)     the next try, with nothing in the way. While the files are handed over it is HoldWrites that tries
///   close-replaced-chat        ForgetAsync of every id that the chat had before
///   send, sending-not-written, cannot-record   OnTurnEndedAsync(done)
///   send-anyway                the queue's op sendUnsaved
///   hand-over, call-off…       HoldWrites and ResumeWrites, in the order of SessionServer.LiveUpgrade
///   hand-on(-blocked)          the next service reads the files
///
/// The files are looked at past any server, and compared with what the user queued. The driver's own: that the disk is full, and that the
/// window closed the replaced chat.
/// </summary>
sealed class ChatQueueSaveDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-whose-queue-cannot-be-saved";

    private const string Prompt = "the first prompt", Later = "the second prompt";

    private readonly QueueFiles _files = new(root);
    private readonly List<QueueServer> _servers = [];
    private readonly List<string> _queued = [Prompt, Later];
    private readonly List<string> _formerChats = [];
    private readonly HashSet<string> _blocked = [];
    private string _chat = "chat-1";
    private bool _full, _closed, _handingOver, _byUser;
    private volatile bool _oldFileHeld, _oldFileAtSend;

    private QueueServer Server => _servers[^1];
    private bool HandedOn => _servers.Count > 1;

    public async Task<Reply?> StartAsync()
    {
        StatewalkSeams.Reached = point =>
        {
            if (_oldFileHeld && point == "chat.queue.copied") throw new IOException("held by a scanner");
        };
        _servers.Add(new QueueServer(root));
        Server.Agent.Taking = () => _oldFileAtSend = OldFiles(_files.All()).Count > 0;
        foreach (var prompt in _queued) await Server.Queue.ApplyAsync(_chat, "add", prompt, null);
        return null;
    }

    public void Dispose()
    {
        StatewalkSeams.Reached = null;
        foreach (var server in _servers) server.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var queue = Server.Queue;
        switch (r.Action)
        {
            case "fill":
                _full = true;
                Block(_chat);
                return Reply.Done();
            case "change-not-written":
                Block(_chat);
                _queued.Add($"prompt {_queued.Count + 1}");
                await queue.ApplyAsync(_chat, "add", _queued[^1], null);
                return Reply.Done();
            case "restart-chat-not-written":
                _formerChats.Add(_chat);
                var next = $"chat-{_formerChats.Count + 1}";
                Block(next);
                await queue.AdoptAsync(next, _chat, contextRestored: true);
                _chat = next;
                return Reply.Done();
            case "old-file-held":
                _oldFileHeld = true;
                return await SaveAgainAsync();
            case "write-again" or "write-again-and-send":
                _oldFileHeld = false;
                return await SaveAgainAsync();
            case "close-replaced-chat":
                foreach (var chat in _formerChats) await queue.ForgetAsync(chat);
                _closed = true;
                return Reply.Done();
            case "send" or "cannot-record":
                await Server.TurnEndsAsync(_chat, staysIdle: true);
                return Reply.Done();
            case "sending-not-written":
                Block(_chat);
                await Server.TurnEndsAsync(_chat, staysIdle: true);
                return Reply.Done();
            case "send-anyway":
                var given = Given;
                await queue.ApplyAsync(_chat, "sendUnsaved", null, null);
                if (Given == given) return Reply.Refused("not-offered", "nothing waits only for its save, and nothing is sent");
                _byUser = true;
                return Reply.Done();
            case "hand-over":
                _handingOver = true;
                return HoldWrites();
            case "hand-on" or "hand-on-blocked":
                _servers.Add(new QueueServer(root));
                return Reply.Done();
            case "call-off" or "call-off-not-written" or "call-off-and-send":
                _handingOver = false;
                queue.ResumeWrites();
                await SettledAsync();
                return Reply.Done();
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    /// <summary>The chat's file can be written again, and the server's next try comes: its longest wait is a minute.</summary>
    private async Task<Reply> SaveAgainAsync()
    {
        foreach (var folder in _blocked) Directory.Delete(folder);
        _blocked.Clear();
        if (_handingOver) return HoldWrites();
        Server.Clock.Advance(TimeSpan.FromMinutes(1));
        await SettledAsync();
        return Reply.Done();
    }

    /// <summary>What the server says of the files decides whether the next one may read them, so it has to be true.</summary>
    private Reply HoldWrites()
    {
        var saved = Server.Queue.HoldWrites(Waits.Bound);
        return saved == (QueueState() == "Saved") ? Reply.Done()
            : Reply.Refused("wrong-word", $"the server says {(saved ? "saved" : "not saved")}, and the queue is {QueueState()}");
    }

    /// <summary>A timer's work has the chat's gate by the time the clock has moved: this comes after it.</summary>
    private Task SettledAsync() => Server.Queue.HoldAsync(_chat, () => null).WaitAsync(Waits.Bound);

    /// <summary>The queue file of <paramref name="chat"/> can't be written: a folder has the name of its next version.</summary>
    private void Block(string chat)
    {
        var folder = _files.PathOf(chat) + ".tmp";
        Directory.CreateDirectory(folder);
        _blocked.Add(folder);
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Disk" => Reply.Ok(_full ? "Full" : "Works"),
        "Queue" => Reply.Ok(QueueState()),
        "Notice" => Reply.Ok(Server.Queue.Snapshot(_chat).NotSaved ? "Said" : "Quiet"),
        "OldFile" => Reply.Ok(_formerChats.Count == 0 ? "None" : OldFiles(_files.All()).Count > 0 ? "Kept" : "Gone"),
        "OldChat" => Reply.Ok(_closed ? "Closed" : "Listed"),
        "Prompt" => Reply.Ok(PromptState()),
        "Server" => Reply.Ok(ServerState()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private List<QueueFiles.QueueFile> OldFiles(List<QueueFiles.QueueFile> files) => files.FindAll(f => _formerChats.Contains(f.Chat));

    private int Given => _servers.Sum(s => s.Agent.Given(Prompt));
    private IEnumerable<string> Unsent => _queued.Where(p => p != Prompt || Given == 0);

    private string QueueState()
    {
        var files = _files.All();
        var old = OldFiles(files);
        if (files.Find(f => f.Chat == _chat) is not { } file)
            return old.Exists(f => Unsent.All(f.Lists)) ? "Moved" : "no file lists the prompts";
        if (!Unsent.All(file.Lists)) return "Behind";
        if (old.Count > 0) return "Twice";
        return _files.IsMarked(_chat) ? "InDoubt" : "Saved";
    }

    private string PromptState()
    {
        if (Given > 1) return "sent twice";
        if (Given == 1)
        {
            if (_byUser) return "SentUnsaved";
            if (_oldFileAtSend) return "sent while an old file lists it";
            return _files.All().Exists(f => f.Lists(Prompt)) ? "sent, and a file lists it" : "Sent";
        }
        if (Server.StateOf(_chat, Prompt) is not ChatQueueStates.Queued and var state) return state ?? "lost";
        var queue = Server.Queue.Snapshot(_chat);
        if (queue.Paused != ChatQueuePauses.NotSaved) return "Waiting";
        // While the files are handed over the user can send nothing.
        return _handingOver || queue is { CanSendUnsaved: true, SaveProblem: not null } ? "Blocked" : "waits, and the chat does not offer to send it";
    }

    private string ServerState()
    {
        if (HandedOn) return Unsent.All(p => Server.StateOf(_chat, p) == ChatQueueStates.Queued) ? "HandedOn" : "the next server lacks a prompt";
        // What a live upgrade asks before it begins (SessionServer.LiveUpgrade).
        if (Server.Queue.NotSaved(TimeSpan.Zero) is null != (QueueState() == "Saved")) return "the server is wrong about what is saved";
        return _handingOver ? "HandingOver" : "Serving";
    }
}
