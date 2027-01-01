using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/mailbox.kdl against the daemon's messaging: a MessageRpcHandler over a ProcessRpcHandler holding two
/// terminals, the lead (a bash) and the mate (claude), each with a token minted for it (ProcessTokens), both held
/// by a window connection that declared itself the user's window. The terminals have no program behind them
/// (<see cref="FeedPty"/>): what the mate's agent prints is fed, what the daemon types into it is kept.
///
/// Bindings (docs/features/process-messaging.md):
///   send / sendWhileIdle   msg.send {to: mate, text} with the lead's token
///   recv                   msg.recv with the mate's token (everything waiting is taken)
///   ack / ackOneOfTwo      msg.ack {ids: [m]} with the mate's token; `acked: 0` is the refusal not-queued
///   stranger               the lead's token naming the mate's mailbox (`as: mate`)
///   becomeIdle / Busy      process.reportActivity {state, lifecycle: hook:Stop | hook:UserPromptSubmit} with the
///                          mate's token (what its Claude Code hooks send), then one activity tick (what the
///                          daemon's timer does), and the ping that tick started, settled
///   titlePing / titleTask  the mate prints OSC 2 with the ping line, or with "Review the parser"
/// Observed: msg.status {ids} as the lead (Message); msg.waiting {processId: mate} as the window (unread);
/// msg.directory's name for the mate; and the ping lines typed into the mate's terminal (pings).
/// </summary>
sealed class MailboxDriver : IScenarioDriver
{
    public const string Fixture = "lead-and-claude-mate";
    private const string FirstTitle = "Fix the dispatcher";

    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();
    private readonly ProcessRpcHandler _processes;
    private readonly MessageRpcHandler _handler;
    private readonly ActivityPublisher _publisher;
    private readonly Peer _window;
    private readonly Peer _leadPeer;
    private readonly Peer _matePeer;
    private readonly FeedPty _matePty = new();
    private readonly FeedPty _leadPty = new();
    private readonly ManagedProcess _lead;
    private readonly ManagedProcess _mate;
    private readonly string _leadToken;
    private readonly string _mateToken;
    private readonly Dictionary<string, string> _messageIds = new(StringComparer.Ordinal);

    public MailboxDriver()
    {
        _processes = new ProcessRpcHandler(new(), _clients);
        // Typing a ping waits over a second for the box to settle around Enter; every wait here is made one at a time.
        _processes.Input.Time = new JumpingTimeProvider();
        _handler = new MessageRpcHandler(_processes, () => new Dictionary<string, (string Id, string Name)>());
        _handler.Ping.Enabled = true;
        _publisher = new ActivityPublisher(_processes);
        _window = new Peer(_clients);
        _window.Client.TryDeclareWindow();
        _leadPeer = new Peer(_clients);
        _matePeer = new Peer(_clients);
        var tag = Guid.NewGuid().ToString("N")[..8];
        _lead = Terminal("sw-lead-" + tag, "bash", _leadPty);
        _mate = Terminal("sw-mate-" + tag, "claude", _matePty);
        _leadToken = ProcessTokens.Issue(_lead.Model.Id);
        _mateToken = ProcessTokens.Issue(_mate.Model.Id);
    }

    private ManagedProcess Terminal(string id, string command, FeedPty pty)
    {
        var process = new ManagedProcess(new ProcessModel
        {
            Id = id, SessionManagerId = "sm-statewalk", Kind = ProcessKind.Pty, Command = command, Name = command,
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        }, pty, onExited: null, hasScreen: true) { ProcessTable = () => [] };
        process.AttachAndStartReading(_window.Client);
        _processes.SeedProcessForTest(process);
        _processes.SeedOwnerForTest(id, _window.Client.Id);
        return process;
    }

    /// <summary>The fixture's last step: the mate's agent is working, titled with what it is doing.</summary>
    public async Task<Reply?> StartAsync()
    {
        // Claude Code's input box is on its screen all the time; without one nothing is typed into it. The title is read after it.
        const string rule = "────────────────────────────────────────";
        _matePty.Feed($"{rule}\r\n❯\u00a0\r\n{rule}\r\n  ? for shortcuts");
        if (await TitleAsync(FirstTitle) is { } fault) return fault;
        return await LifecycleAsync(ActivityClassifier.Working, "hook:UserPromptSubmit");
    }

    public void Dispose()
    {
        _publisher.Dispose();
        foreach (var p in new[] { _lead, _mate })
        {
            ProcessTokens.Revoke(p.Model.Id);
            try { p.Dispose(); } catch (Exception) { }
        }
    }

    private int Pings => Regex.Matches(_matePty.Typed, @"\[beagleterm\] \d+ unread").Count;

    public async Task<Reply> PerformAsync(Request r)
    {
        var inst = r.Instance!;
        switch (r.Action)
        {
            case "send" or "sendWhileIdle":
            {
                if (_messageIds.ContainsKey(inst)) return Reply.Unsupported($"{inst} was sent already; another is another message");
                var frame = await Rpc.CallAsync(_handler, _leadPeer, "msg.send",
                    new JsonObject { ["to"] = _mate.Model.Id, ["text"] = "statewalk " + inst, ["callerToken"] = _leadToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                var result = frame.GetProperty("result");
                var delivery = result.GetProperty("results")[0];
                if (!delivery.GetProperty("delivered").GetBoolean())
                    return Reply.Refused(delivery.TryGetProperty("reason", out var why) ? why.GetString() ?? "not-delivered" : "not-delivered", null);
                _messageIds[inst] = result.GetProperty("messageId").GetString()!;
                await SettledAsync();
                return Reply.Done();
            }
            case "recv":
            {
                var (peer, args) = AsReader(r.Role);
                var frame = await Rpc.CallAsync(_handler, peer, "msg.recv", args);
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "ack" or "ackOneOfTwo":
            {
                if (!_messageIds.TryGetValue(inst, out var id)) return Reply.Refused("not-queued", $"{inst} was never sent: nothing to ack");
                var (peer, args) = AsReader(r.Role);
                args["ids"] = new JsonArray(id);
                var frame = await Rpc.CallAsync(_handler, peer, "msg.ack", args);
                if (Rpc.Refusal(frame) is { } refused) return refused;
                return frame.GetProperty("result").GetProperty("acked").GetInt32() == 0
                    ? Reply.Refused("not-queued", "msg.ack acked 0")
                    : Reply.Done();
            }
            case "becomeIdle":
                return await LifecycleAsync(ActivityClassifier.Idle, ManagedProcess.StopHookSource) ?? Reply.Done();
            case "becomeBusy":
                return await LifecycleAsync(ActivityClassifier.Working, "hook:UserPromptSubmit") ?? Reply.Done();
            case "titlePing":
                // The ping line as the agent titles itself from it (Claude Code puts a glyph in front).
                return await TitleAsync("✳ [beagleterm] 1 unread message from " + _lead.Model.Id + " bash (m1): read it with message_read") ?? Reply.Done();
            case "titleTask":
                return await TitleAsync("Review the parser") ?? Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>The reader's connection and arguments: the mate's own token, or the lead's naming the mate (stranger).</summary>
    private (Peer Peer, JsonObject Args) AsReader(string? role) => role == "stranger"
        ? (_leadPeer, new JsonObject { ["as"] = _mate.Model.Id, ["callerToken"] = _leadToken })
        : (_matePeer, new JsonObject { ["callerToken"] = _mateToken });

    /// <summary>The mate's hook reports its turn; one activity tick follows, and any ping it started settles.</summary>
    private async Task<Reply?> LifecycleAsync(string state, string lifecycle)
    {
        var frame = await Rpc.CallAsync(_processes, _matePeer, "process.reportActivity", new JsonObject
        {
            ["processId"] = _mate.Model.Id, ["state"] = state, ["lifecycle"] = lifecycle, ["callerToken"] = _mateToken,
        });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"process.reportActivity refused: {refused.Code} {refused.Message}");
        _publisher.Poll(DateTime.UtcNow);
        await SettledAsync();
        return null;
    }

    private async Task SettledAsync()
    {
        await _handler.Ping.WhenSettled(_mate.Model.Id).WaitAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>The mate's agent sets its window title (OSC 2); waits until the screen has it.</summary>
    private async Task<Reply?> TitleAsync(string title)
    {
        _matePty.Feed($"\u001b]2;{title}\u0007");
        // The screen keeps the title as the daemon's own parser makes it: the activity glyph an agent spins in front
        // of it removed, and capped.
        var shown = OscSignals.ParseTitle("2;" + title);
        return await Waits.UntilAsync(() => _mate.CurrentSurface().Title == shown)
            ? null
            : Reply.Fault($"the title '{title}' never reached the mate's screen (it shows '{_mate.CurrentSurface().Title}')");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Inbox")
        {
            var waiting = await Rpc.CallAsync(_handler, _window, "msg.waiting", new JsonObject { ["processId"] = _mate.Model.Id, ["window"] = true });
            if (Rpc.Refusal(waiting) is { } refused) return Reply.Fault($"msg.waiting refused: {refused.Code}");
            var directory = await Rpc.CallAsync(_handler, _window, "msg.directory", new JsonObject { ["window"] = true });
            if (Rpc.Refusal(directory) is { } refusedDir) return Reply.Fault($"msg.directory refused: {refusedDir.Code}");
            var row = directory.GetProperty("result").GetProperty("processes").EnumerateArray()
                .FirstOrDefault(p => p.GetProperty("processId").GetString() == _mate.Model.Id);
            var name = row.ValueKind == JsonValueKind.Undefined ? "(not listed)" : row.GetProperty("name").GetString();
            // Its activity as every window lists it; whether a ping is owed shows only in the pings that follow.
            var activity = await Rpc.CallAsync(_processes, _window, "process.listActivity", new JsonObject { ["window"] = true });
            var mine = activity.GetProperty("result").GetProperty("processes").EnumerateArray()
                .FirstOrDefault(p => p.GetProperty("processId").GetString() == _mate.Model.Id);
            var activityState = mine.ValueKind == JsonValueKind.Undefined ? "(not listed)" : mine.GetProperty("state").GetString();
            return new Reply
            {
                Result = "ok",
                State = activityState switch { "working" => "Working", "idle" => "Idle", _ => $"Other({activityState})" },
                Fields = new()
                {
                    ["unread"] = waiting.GetProperty("result").GetProperty("unread").GetInt32(),
                    ["pings"] = Pings,
                    ["name"] = name,
                },
            };
        }
        if (!_messageIds.TryGetValue(instance, out var id)) return Reply.Ok("Absent");
        var frame = await Rpc.CallAsync(_handler, _leadPeer, "msg.status", new JsonObject { ["ids"] = new JsonArray(id), ["callerToken"] = _leadToken });
        if (Rpc.Refusal(frame) is { } refusedStatus) return Reply.Fault($"msg.status refused: {refusedStatus.Code}");
        var message = frame.GetProperty("result").GetProperty("messages")[0];
        var state = message.GetProperty("state").GetString();
        var via = message.TryGetProperty("recipients", out var rs) && rs.GetArrayLength() > 0 && rs[0].TryGetProperty("via", out var v)
            ? v.GetString() : null;
        return Reply.Ok((state, via) switch
        {
            ("queued", _) => "Queued",
            ("read", "recv") => "Read",
            ("read", "ack") => "Acked",
            _ => $"Other({state} via {via})",
        });
    }
}
