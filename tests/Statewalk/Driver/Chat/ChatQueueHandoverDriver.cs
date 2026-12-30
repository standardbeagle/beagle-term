using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Sessions;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/chat-queue-handover.kdl against two ProcessRpcHandlers over one folder of transcripts: the old server's and the new one's.
/// Each has its own connection to the same agent, as to the PTY host, which gives the old one again what it did not read itself. The
/// agent answers a first prompt meanwhile, and ends that while the new server has the chat.
///
/// Bindings:
///   take-over   the old one's FreezeAsync, DescribeForHandover and HoldWrites, then the new one's AdoptHandedOver
///   serve       the old one's ForgetHandedOver and the new one's ContinueQueuesTakenOver. The agent takes nothing yet, so the send waits
///   new-sends   the agent takes what the new server sends; before it serves there is nothing to take
///   fail        the new server is gone, and the old one's ResumeWrites and ThawAsync
///   old-sends   the old one reads that the turn ended
///
/// The driver's own: the agent, and that there was a new server (a chat that is back looks like one that never left). It plays the order of
/// LiveUpgradeLaunch.CompleteAsync: that a real launch says "serving" before the queues go on is not checked here.
/// </summary>
sealed class ChatQueueHandoverDriver(string root) : IScenarioDriver
{
    public const string Fixture = "a-chat-with-a-queued-prompt-is-handed-over";

    private const string First = "the work of now", Prompt = "the next thing";
    private const string TurnEnds = """{"type":"result","subtype":"success","is_error":false,"result":"done"}""" + "\n";

    private readonly string _chat = "chat-" + Guid.NewGuid().ToString("N");
    private readonly List<Server> _servers = [];

    private Server Old => _servers[0];
    private Server? New => _servers.Count > 1 ? _servers[1] : null;

    private sealed class Server
    {
        private readonly ConcurrentQueue<string> _taken = new();
        private readonly ManualResetEventSlim _takes = new(true);
        private int _waiting;

        public Server(string root, string chat)
        {
            Files = new TranscriptStore(root);
            Rpc = new ProcessRpcHandler(new(), new(), Files);
            Agent = new FeedPty { SupportsCancellableRead = true, OnTyped = Take };
            Chat = new ManagedProcess(new ProcessModel
            {
                Id = chat, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = "/stubbed/claude", Name = "claude",
                StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
            }, Agent, onExited: null, hasScreen: false);
        }

        public TranscriptStore Files { get; }
        public ProcessRpcHandler Rpc { get; }
        public FeedPty Agent { get; }
        public ManagedProcess Chat { get; }
        public ChatQueueService Queue => Rpc.ChatQueueForTest;
        public bool HasChat => Rpc.LiveProcesses().Any(p => p.Id == Chat.Id);
        /// <summary>A write that the agent has not taken yet.</summary>
        public bool Sends => Volatile.Read(ref _waiting) > 0;

        private void Take(string line)
        {
            Interlocked.Increment(ref _waiting);
            _takes.Wait(TimeSpan.FromSeconds(30));
            _taken.Enqueue(line);
            Interlocked.Decrement(ref _waiting);
        }

        public void AgentTakes(bool takes)
        {
            if (takes) _takes.Set();
            else _takes.Reset();
        }

        public int Taken(string prompt) => _taken.Count(line => line.Contains(prompt, StringComparison.Ordinal));

        /// <summary>The agent's turn ends, and the queue is through with whatever it did about it.</summary>
        public async Task<bool> TurnEndsAsync()
        {
            Agent.Feed(TurnEnds);
            if (!await Waits.UntilAsync(() => Agent.IsRead)) return false;
            await Queue.HoldAsync(Chat.Id, () => null).WaitAsync(Waits.Bound);
            return true;
        }
    }

    private Server Start()
    {
        var server = new Server(root, _chat);
        _servers.Add(server);
        return server;
    }

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(root);
        var old = Start();
        old.Rpc.AdoptHandedOver(old.Chat, new HandedProcess
        {
            Id = _chat, SessionManagerId = "sm-statewalk", Pid = 0, MasterFd = -1, Pidfd = -1,
            Command = "/stubbed/claude", Name = "claude", Cols = 80, Rows = 24,
        });
        old.Rpc.ContinueQueuesTakenOver();
        await old.Queue.ApplyAsync(_chat, "add", First, null);
        if (!await Waits.UntilAsync(() => old.Taken(First) == 1)) return Reply.Fault("the agent did not get its first prompt");
        await old.Queue.ApplyAsync(_chat, "add", Prompt, null);
        return null;
    }

    public void Dispose()
    {
        foreach (var server in _servers)
        {
            server.AgentTakes(true);
            server.Rpc.DisposeChatQueue();
            server.Chat.Dispose();
            server.Agent.Dispose();
            server.Files.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10));
        }
        ProcessTokens.Revoke(_chat);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "take-over": return await TakeOverAsync();
            case "serve":
                New!.AgentTakes(false);
                Old.Rpc.ForgetHandedOver(Old.Chat);
                New.Rpc.ContinueQueuesTakenOver();
                return await Waits.UntilAsync(() => New.Sends) ? Reply.Done() : Reply.Fault("the new server serves and sends nothing");
            case "fail":
                await New!.Chat.FreezeAsync(Waits.Bound);
                New.Rpc.ForgetHandedOver(New.Chat);
                New.Rpc.DisposeChatQueue();
                ((IHandoverParticipant)Old.Rpc).ResumeWrites();
                await Old.Chat.ThawAsync();
                await Old.Queue.HoldAsync(_chat, () => null).WaitAsync(Waits.Bound);
                return Reply.Done();
            case "new-sends":
                if (New is not { HasChat: true } next) return Reply.Refused("no-chat", "no new server has the chat");
                var had = next.Taken(Prompt);
                next.AgentTakes(true);
                await next.Queue.HoldAsync(_chat, () => null).WaitAsync(Waits.Bound);
                return next.Taken(Prompt) > had ? Reply.Done() : Reply.Refused("waits", "the new server sends nothing");
            case "old-sends":
                return await Old.TurnEndsAsync() ? Reply.Done() : Reply.Fault("the old server does not read the agent");
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private async Task<Reply> TakeOverAsync()
    {
        if (!await Old.Chat.FreezeAsync(Waits.Bound)) return Reply.Fault("the old server's read did not stop");
        var described = Old.Rpc.DescribeForHandover(Old.Chat, -1, -1, screen: null) with { PipeState = Old.Chat.DescribePipeState() };
        var handed = JsonSerializer.Deserialize<HandedProcess>(JsonSerializer.Serialize(described, HandoverManifest.Json), HandoverManifest.Json)!;
        // The product gives this 0.75 s and calls the upgrade off after it. That is not the model's subject, so a slow machine gets longer.
        string? problem = null;
        if (!await Waits.UntilAsync(() => (problem = ((IHandoverParticipant)Old.Rpc).HoldWrites()) is null)) return Reply.Fault(problem!);

        var next = Start();
        next.Chat.RestorePipeState(handed.PipeState!, next.Files, claudeResume: null);
        next.Rpc.AdoptHandedOver(next.Chat, handed);
        return await next.TurnEndsAsync() ? Reply.Done() : Reply.Fault("the new server does not read the agent");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Chat" => Reply.Ok((Old.HasChat, New?.HasChat) switch
        {
            (true, null) => "Old",
            (true, true) => "Taken",
            (false, true) => "New",
            (true, false) => "Back",
            _ => "nobody has the chat",
        }),
        "Prompt" => PromptState(),
        "Turn" => Reply.Ok(Old.Taken(Prompt) > 0 ? "OldSent" : "Unsent"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply PromptState()
    {
        var taken = _servers.Sum(s => s.Taken(Prompt));
        if (taken > 0) return Reply.Ok(taken == 1 ? "Sent" : "SentTwice");
        var server = New is { HasChat: true } next ? next : Old;
        if (server.Sends) return Reply.Ok("Waiting"); // written, and the agent has not taken it
        return server.Queue.Snapshot(_chat).Items.Any(i => (string)i["text"]! == Prompt) ? Reply.Ok("Waiting") : Reply.Fault("the prompt is neither sent nor in the queue");
    }
}
