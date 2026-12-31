using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/agent-notice-behind-attach.kdl: the real <see cref="AcpRpcHandler"/> with its surface, journal and prompt queue. A window attaches to
/// a chat (acp.attach) while another client adds a prompt to the chat's queue (acp.queue), which raises the notice. The chat has no agent, so
/// its queue is paused from the start and an added prompt is one change and one notice.
///
/// The attach is held where the window takes a line (its stream does not finish the write), and at BeforeAttachedForTest, between the
/// transcript and the statement. The notice is held at the pause point <c>agent.notice.raised</c>, before it asks who holds the chat.
///
/// Bindings: beginStatement = the write of acp.created ends, and the attach runs up to its statement; stateBefore and stateAfter = it composes the
/// statement and is held writing it; flush = that write ends, and it is held writing the notice; endReplay = it runs to its end;
/// change = acp.queue, up to the pause point; drop, hold and send = the notice goes on.
/// Observed: what the window was sent, line by line; the queue as the daemon has it; and, by reflection, what the journal holds back for the
/// attach, which no client can see. A notice that waits on the chat's send chain is neither held nor dropped, and is shown as such.
/// </summary>
sealed class AgentNoticeAttachDriver : IScenarioDriver
{
    public const string Fixture = "a-window-attaches-to-a-chat";
    private const string Chat = "sw-chat", Earlier = "typed earlier", Typed = "typed now";
    private const string Attach = "attach", Notice = "notice", Raised = "agent.notice.raised", BeforeStatement = "attach.beforeStatement";

    private static readonly FieldInfo s_held = typeof(AgentSessionEntry).GetField("_held", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("AgentSessionEntry has no _held");

    private readonly SeamControl _seams = new();
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly WindowStream _window = new();
    private readonly ServerClient _windowClient;
    private readonly Peer _other;
    private readonly TranscriptStore _store;
    private readonly AcpRpcHandler _handler;
    private readonly AgentSessionEntry _entry;
    private Task _attach = Task.CompletedTask;
    private Flight? _notice;

    public AgentNoticeAttachDriver(string directory)
    {
        _store = new TranscriptStore(directory);
        _handler = new AcpRpcHandler(_clients, _store);
        _other = new Peer(_clients);
        _windowClient = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(_window, new UTF8Encoding(false)) { AutoFlush = true });
        _clients[_windowClient.Id] = _windowClient;
        _handler.SeedAttachedJournalSessionForTest(Chat, _windowClient.Id);
        _handler.MarkCreatedForTest(Chat);
        var journal = _handler.SurfaceForTest.Journal;
        journal.DetachClient(_windowClient.Id);
        _entry = journal.TryGet(Chat, out var entry) ? entry : throw new InvalidOperationException("the chat is not in the journal");
        _handler.SurfaceForTest.SendGated(Chat, "acp.delta", new { sessionId = Chat, content = "history" });
        _handler.SurfaceForTest.BeforeAttachedForTest = _ => _seams.Reach(BeforeStatement);
        _seams.Arm(Attach, BeforeStatement);
        _seams.Arm(Notice, Raised);
    }

    public async Task<Reply?> StartAsync()
    {
        var added = await Rpc.CallAsync(_handler, _other, "acp.queue", Add(Earlier));
        if (Rpc.Refusal(added) is { } refused) return Reply.Fault($"the queue took no prompt: {refused.Message}");
        _window.HoldAt("acp.created");
        var request = BeagleTerm.Terminal.JsonRpcProtocol.TryParseRequest(BeagleTerm.Terminal.JsonRpcProtocol.SerializeRequest(
            1, "acp.attach", new { sessionId = Chat, correlationId = "sw-attach" }))!;
        _attach = SeamControl.Start(Attach, () => _handler.HandleAsync("acp.attach", _windowClient, request, CancellationToken.None));
        await AttachStopsAsync();
        return _window.HeldAt == "acp.created" ? null : Reply.Fault($"the attach did not write acp.created: [{string.Join(", ", Methods())}]");
    }

    public void Dispose()
    {
        _window.LetGo();
        _seams.Dispose();
        Task.WhenAll(_attach, _notice?.Reply ?? Task.CompletedTask).ContinueWith(_ => { }, TaskScheduler.Default).Wait(Waits.Bound);
        _handler.DisposeAsync().AsTask().Wait(Waits.Bound);
        _windowClient.DisposeAsync().AsTask().Wait(Waits.Bound);
        _other.Client.DisposeAsync().AsTask().Wait(Waits.Bound);
        _store.DisposeAsync().AsTask().Wait(Waits.Bound);
    }

    private JsonObject Add(string text) =>
        new() { ["sessionId"] = Chat, ["op"] = "add", ["text"] = text, ["force"] = _windowClient.Id };

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "beginStatement":
                _window.LetGo();
                await AttachStopsAsync();
                return Reply.Done();
            case "stateBefore" or "stateAfter":
                _window.HoldAt("acp.attached");
                _seams.Go(Attach);
                await AttachStopsAsync();
                return Reply.Done();
            case "flush":
                _window.HoldAt("acp.queue");
                _window.LetGo();
                await AttachStopsAsync();
                return Reply.Done();
            case "endReplay":
                _window.LetGo();
                await _attach.WaitAsync(Waits.Bound);
                return Reply.Done();
            case "change":
                _notice = Flight.Send(Notice, _handler, _other, "acp.queue", Add(Typed));
                await _seams.ParkedOrEndedAsync(Notice, _notice.Reply);
                return _notice.Outcome is { Length: > 0 } refused ? Reply.Refused(refused, "the queue took no prompt") : Reply.Done();
            case "drop" or "hold" or "send":
                if (!_seams.Go(Notice)) return Reply.Refused("not-raised", "no notice waits to be sent");
                await _notice!.Reply.WaitAsync(Waits.Bound);
                // With no attach in progress nothing stands before it on the chain.
                if (r.Action == "send" && Chain is { } sent) await sent.WaitAsync(Waits.Bound);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>Waits until the attach is held at a write or before its statement, or has ended.</summary>
    private async Task AttachStopsAsync()
    {
        if (!await Waits.UntilAsync(() => _attach.IsCompleted || _window.HeldAt is not null || _seams.ParkedAt(Attach) is not null))
            throw new TimeoutException("the attach neither stopped nor ended");
        if (_attach.IsFaulted) await _attach;
    }

    private Task? Chain => _handler.SurfaceForTest.SendChainForTest(Chat);

    private static string? MethodOf(JsonElement line) => line.TryGetProperty("method", out var m) ? m.GetString() : null;
    private List<string> Methods() => _window.Lines.Select(l => MethodOf(l) ?? "(reply)").ToList();

    private static bool TellsOfTheChange(JsonElement line) => line.GetProperty("params").GetProperty("queue").GetProperty("items")
        .EnumerateArray().Any(i => i.GetProperty("text").GetString() == Typed);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(Reply.Ok(machine switch
    {
        "Attach" => AttachState(),
        "Chat" => _handler.QueueForTest.Snapshot(Chat).Items.Any(i => (string?)i["text"] == Typed) ? "After" : "Before",
        "Statement" => StatementState(),
        "Notice" => NoticeState(),
        _ => $"Other(no observation for {machine})",
    }));

    private string AttachState()
    {
        var sent = Methods();
        if (_attach.IsCompleted)
        {
            if (_entry.IsReplaying) return "Other(the attach has ended and its window is still open)";
            return sent.Take(4).SequenceEqual(["(reply)", "acp.created", "acp.delta", "acp.attached"]) ? "Live" : $"Other(the window was sent [{string.Join(", ", sent)}])";
        }
        if (_seams.ParkedAt(Attach) == BeforeStatement || sent.Contains("acp.attached")) return "Stating";
        return _window.HeldAt == "acp.created" ? "Replaying" : $"Other(the attach is held at {_window.HeldAt ?? "nothing"})";
    }

    private string StatementState() => _window.Lines.Where(l => MethodOf(l) == "acp.attached").ToList() switch
    {
        [] => "Unwritten",
        [var one] => TellsOfTheChange(one) ? "SaysAfter" : "SaysBefore",
        var several => $"Other({several.Count} statements)",
    };

    private string NoticeState()
    {
        if (_notice is null) return "None";
        if (_seams.ParkedAt(Notice) is not null) return "Raised";
        var sent = Methods();
        switch (sent.Count(m => m == "acp.queue"))
        {
            case 0: break;
            case 1:
                if (sent.IndexOf("acp.queue") < sent.IndexOf("acp.attached") || !sent.Contains("acp.attached")) return "Other(sent ahead of the statement)";
                return TellsOfTheChange(_window.Lines.First(l => MethodOf(l) == "acp.queue")) ? "Delivered" : "Other(it does not tell of the change)";
            case var n: return $"Other(sent {n} times)";
        }
        // Queued for the window beside the attach: it goes out as soon as the attach's own write ends, wherever that is.
        if (Chain is { IsCompleted: false }) return "Other(on its way to the window, beside the attach)";
        return ((System.Collections.ICollection)s_held.GetValue(_entry)!).Count > 0 ? "Held" : "Dropped";
    }

    /// <summary>What the window is sent, line by line. The write of a line that is to be held does not finish until it is let go.</summary>
    private sealed class WindowStream : MemoryStream
    {
        private readonly object _gate = new();
        private readonly List<byte> _partial = [];
        private readonly List<JsonElement> _lines = [];
        private string? _holdAt, _heldAt;
        private TaskCompletionSource? _go;

        public IReadOnlyList<JsonElement> Lines { get { lock (_gate) return [.. _lines]; } }
        /// <summary>The method of the line whose write is held, or null.</summary>
        public string? HeldAt { get { lock (_gate) return _heldAt; } }

        /// <summary>The next line of <paramref name="method"/> is held, once.</summary>
        public void HoldAt(string method) { lock (_gate) _holdAt = method; }

        /// <summary>The write that is held ends.</summary>
        public void LetGo()
        {
            TaskCompletionSource? go;
            lock (_gate) (go, _go, _heldAt) = (_go, null, null);
            go?.SetResult();
        }

        private Task Take(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                var held = Task.CompletedTask;
                foreach (var b in bytes)
                {
                    if (b != (byte)'\n') { _partial.Add(b); continue; }
                    var line = JsonSerializer.Deserialize<JsonElement>(_partial.ToArray());
                    _partial.Clear();
                    _lines.Add(line);
                    if (_holdAt is null || MethodOf(line) != _holdAt) continue;
                    (_heldAt, _holdAt) = (_holdAt, null);
                    _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    held = _go.Task;
                }
                return held;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Take(buffer.AsSpan(offset, count)).GetAwaiter().GetResult();
        public override void Write(ReadOnlySpan<byte> buffer) => Take(buffer).GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Take(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => new(Take(buffer.Span));
    }
}
