using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-restart.kdl against a ChatQueueService and the next one over the same files. The chat has two queued prompts, so its
/// file stays when the first is sent; the model's prompt is the first. The agent is in a turn until a step ends that.
///
/// Bindings:
///   send, send-by-itself     OnTurnEndedAsync(done). A send is held where the agent takes the prompt, with "being sent" on disk
///   taken, taken-not-saved   the agent takes it; for the second the file can't be written any more
///   send-anyway              the user's Send now, which can't be saved, and Send anyway
///   save-fails               a folder is where the file's next version is written, and the user queues one more prompt
///   agent-ends               OnTurnEndedAsync(exited) and OnAgentExitedAsync, as the exit of an agent calls them
///   agent-back, read-…       AdoptAsync under a new id, as a restart of the chat calls it
///   end                      the server is left alone, as after a crash
///
/// The driver's own: a server that does not record the state, which is this one with the state taken out of the file after each step. The
/// machines Queue, Record and Mark say what was so when the server ended: from then on they show the last look at it, as the next
/// server writes the file for itself.
/// </summary>
sealed class ChatQueueRestartDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-with-queued-prompts";

    private const string Prompt = "the first prompt", Later = "the second prompt";

    private readonly QueueFiles _files = new(root);
    private readonly SeamControl _seams = new();
    private readonly ManualResetEventSlim _takes = new(false);
    private readonly List<QueueServer> _servers = [];
    private readonly List<string> _blocked = [];
    private string _chat = "chat-1";
    private int _chats = 1;
    private volatile bool _held;
    private bool _down, _older, _continued;
    private Task _sending = Task.CompletedTask;
    private (string Queue, string Record, string Mark)? _atEnd;

    private QueueServer Server => _servers[^1];

    public async Task<Reply?> StartAsync()
    {
        _servers.Add(new QueueServer(root));
        await Server.Queue.ApplyAsync(_chat, "add", Prompt, null);
        await Server.Queue.ApplyAsync(_chat, "add", Later, null);
        return null;
    }

    public void Dispose()
    {
        _takes.Set();
        _seams.Dispose();
        try { _sending.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
        foreach (var server in _servers) server.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var reply = await StepAsync(r.Action!);
        if (_older && !_down && _servers.Count == 1 && _files.All() is [{ Header.QueueState: not null } file])
            _files.Rewrite(file, file.Header with { QueueState = null });
        return reply ?? Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<Reply?> StepAsync(string action)
    {
        var queue = Server.Queue;
        switch (action)
        {
            case "send":
                Server.Agent.Taking = () => { _held = true; _seams.Hold(_takes, "the prompt on its way to the agent"); _held = false; };
                _sending = Task.Run(() => Server.TurnEndsAsync(_chat));
                return await Waits.UntilAsync(() => _held || _sending.IsCompleted) && _held ? Reply.Done() : Reply.Refused("not-sent", "the queue does not send the prompt");
            case "taken" or "taken-not-saved":
                if (action == "taken-not-saved") Block(_chat);
                _takes.Set();
                await _sending.WaitAsync(Waits.Bound);
                return Reply.Done();
            case "send-anyway":
                Server.Agent.Idle[_chat] = 0;
                await queue.ApplyAsync(_chat, "sendNow", null, Id(Prompt));
                if (!queue.Snapshot(_chat).CanSendUnsaved) return Reply.Refused("not-offered", "the chat does not offer Send anyway");
                await queue.ApplyAsync(_chat, "sendUnsaved", null, null);
                return Reply.Done();
            case "send-by-itself":
                await Server.TurnEndsAsync(_chat);
                return Reply.Done();
            case "save-fails":
                Block(_chat);
                await queue.ApplyAsync(_chat, "add", "one more", null);
                return Reply.Done();
            case "agent-ends":
                await Server.AgentEndsAsync(_chat);
                return Reply.Done();
            case "agent-back":
                await RestartChatAsync(knows: true);
                return Reply.Done();
            case "stop" or "stop-not-saved" or "stop-older-server":
                await queue.OnUserStopAsync(_chat);
                return Reply.Done();
            case "older-server":
                _older = true;
                return Reply.Done();
            case "end":
                _atEnd = (QueueState(), RecordState(), MarkState());
                _down = true;
                return Reply.Done();
            case "read-running" or "read-stopped" or "read-behind" or "read-half-sent" or "read-unsaid" or "read-fresh":
                if (_files.All() is not [var left]) return Reply.Fault("the chat has not one queue file");
                foreach (var folder in _blocked) Directory.Delete(folder);
                _blocked.Clear();
                _chat = left.Chat;
                _servers.Add(new QueueServer(root));
                _down = false;
                await RestartChatAsync(knows: action != "read-fresh");
                return Reply.Done();
            case "continue":
                await queue.ApplyAsync(_chat, "resume", null, null);
                _continued = true;
                return Reply.Done();
            default: return null;
        }
    }

    private async Task RestartChatAsync(bool knows)
    {
        var next = $"chat-{++_chats}";
        if (_blocked.Count > 0) Block(next);
        await Server.Queue.AdoptAsync(next, _chat, contextRestored: knows);
        _chat = next;
    }

    /// <summary>The queue file of <paramref name="chat"/> can't be written: a folder has the name of its next version.</summary>
    private void Block(string chat)
    {
        var folder = _files.PathOf(chat) + ".tmp";
        Directory.CreateDirectory(folder);
        _blocked.Add(folder);
    }

    private string Id(string prompt) => (string)Server.Queue.Snapshot(_chat).Items.First(i => (string)i["text"]! == prompt)["id"]!;

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Server" => Reply.Ok(ServerState()),
        "Queue" => Reply.Ok(_atEnd?.Queue ?? QueueState()),
        "Record" => Reply.Ok(_atEnd?.Record ?? RecordState()),
        "Mark" => Reply.Ok(_atEnd?.Mark ?? MarkState()),
        "Prompt" => Reply.Ok(PromptState()),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private string? Paused => Server.Queue.Snapshot(_chat).Paused;

    private string ServerState()
    {
        if (_down) return "Down";
        if (_servers.Count == 1) return "Serving";
        if (!Server.Lists(_chat, Later)) return "the chat lost its prompts";
        return Paused switch
        {
            null => _continued ? "Continued" : "GoesOn",
            ChatQueuePauses.FreshSession => "Fresh",
            _ => "Waits",
        };
    }

    private string QueueState() => Paused switch
    {
        null => "Running",
        ChatQueuePauses.Exited => "Resting",
        ChatQueuePauses.Stopped => "Stopped",
        var other => other,
    };

    private string RecordState() => _files.All() is not [var file] ? "not one file" : file.Header.QueueState switch
    {
        null => "SaysNothing",
        ChatQueueStore.Running => "SaysRunning",
        _ => "SaysStopped",
    };

    private string MarkState() => _files.All() is [var file] && _files.IsMarked(file.Chat) ? "Behind" : "None";

    private string PromptState()
    {
        var given = _servers.Sum(s => s.Agent.Given(Prompt));
        if (given > 1) return "SentTwice";
        var written = _files.All().SelectMany(f => f.Items).FirstOrDefault(i => i.Text == Prompt)?.State;
        if (given == 1) return written is null ? "Sent" : "SentAndListed";
        if (written is null) return "lost";
        // Read back as uncertain by the next server.
        return written is ChatQueueStates.Dispatching or ChatQueueStates.Uncertain ? "Sending" : "Waiting";
    }
}
