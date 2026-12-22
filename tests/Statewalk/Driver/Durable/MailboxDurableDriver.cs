using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/mailbox-durable.kdl against the daemon's messaging over a file (<see cref="DaemonOverFiles"/>): the lead (a bash),
/// the mate (claude) and a third terminal, each with its own token.
///
/// Bindings (docs/features/process-messaging.md):
///   send                    msg.send {to: mate, text} with the lead's token
///   sendAgain               the same with retryOf: the id; anything but "delivered, duplicate" is a refusal
///   offer                   msg.recv {willAck: true} as the mate, on one connection
///   read / readWhileFull    msg.recv without willAck as the mate, on another connection
///   replyLost               msg.recv {willAck: true} on a connection that is gone when the reply is written
///   oldReadersReplyLost     the same without willAck
///   readerGoes              the cleanup of the connection that was offered messages (MessageRpcHandler.CleanupClient)
///   lateReaderGoes          the same after the mate's program has ended
///   acknowledge(WhileFull)  msg.ack {ids: [m]}
///   acknowledgeAfterTheEnd  msg.ack {ids} on the connection it was offered to, after the mate's program has ended
///   daemonCrash             another daemon over the same file, which then has the terminals (OnProcessesAdopted)
///   liveUpgrade             the same, after the first daemon froze its mailboxes
///   exits                   the mate's program ends
///   fills / frees           the table refuses inserts and updates (<see cref="PostsFile.Refuse"/>), or no longer
/// Observed: msg.status as the lead, msg.recv {peek: true} as the mate, and the message's row in the file.
/// </summary>
sealed class MailboxDurableDriver : IScenarioDriver
{
    public const string Fixture = "lead-and-mate-over-a-file";
    private const string Table = "inbox";

    private readonly PostsFile _file;
    private readonly string _lead = "sw-lead-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _mate = "sw-mate-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _other = "sw-other-" + Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, string> _tokens;
    private readonly Dictionary<string, string> _messageIds = new(StringComparer.Ordinal);
    private readonly List<DaemonOverFiles> _ended = [];
    private DaemonOverFiles _daemon;
    private Peer _leadPeer;
    /// <summary>The connection that says it will acknowledge, and the one that does not.</summary>
    private Peer _matePeer;
    private Peer _oldReader;
    private bool _exited;
    private bool _full;

    public MailboxDurableDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _tokens = new[] { _lead, _mate, _other }.ToDictionary(id => id, ProcessTokens.Issue);
        (_daemon, _leadPeer, _matePeer, _oldReader) = Start();
    }

    private (DaemonOverFiles, Peer, Peer, Peer) Start()
    {
        var daemon = new DaemonOverFiles(_file.Path);
        daemon.Terminal(_lead, "bash");
        daemon.Terminal(_other, "bash");
        if (!_exited) daemon.Terminal(_mate, "claude");
        daemon.Messages.OnProcessesAdopted();
        return (daemon, daemon.NewPeer(), daemon.NewPeer(), daemon.NewPeer());
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        foreach (var id in _tokens.Keys) ProcessTokens.Revoke(id);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        var inst = r.Instance!;
        switch (r.Action)
        {
            case "fills":
            case "frees":
                _full = r.Action == "fills";
                _file.Refuse(Table, _full, "INSERT", "UPDATE");
                return Reply.Done();
            case "daemonCrash":
                _ended.Add(_daemon);
                (_daemon, _leadPeer, _matePeer, _oldReader) = Start();
                return Reply.Done();
            case "liveUpgrade":
            {
                var donor = _daemon;
                donor.Messages.Mailboxes.Freeze();
                (_daemon, _leadPeer, _matePeer, _oldReader) = Start();
                _ended.Add(donor);
                return Reply.Done();
            }
            case "exits":
                if (!await _daemon.EndAsync(_mate)) return Reply.Fault("the mate did not end");
                _exited = true;
                return Reply.Done();
            case "send":
            case "sendAgain":
            {
                var args = new JsonObject { ["to"] = _mate, ["text"] = "statewalk " + inst, ["callerToken"] = _tokens[_lead] };
                var again = r.Action == "sendAgain";
                if (again && !_messageIds.ContainsKey(inst)) return Reply.Unsupported($"{inst} was never sent: there is no id to send again");
                if (again) args["retryOf"] = _messageIds[inst];
                else if (_messageIds.ContainsKey(inst)) return Reply.Unsupported($"{inst} was sent already; another is another message");
                var frame = await Rpc.CallAsync(_daemon.Messages, _leadPeer, "msg.send", args);
                if (Rpc.Refusal(frame) is { } refused) return refused;
                var result = frame.GetProperty("result");
                var delivery = result.GetProperty("results")[0];
                if (!delivery.GetProperty("delivered").GetBoolean()) return Reply.Refused(delivery.GetProperty("reason").GetString()!, null);
                var id = result.GetProperty("messageId").GetString()!;
                var duplicate = delivery.TryGetProperty("duplicate", out var d) && d.ValueKind == JsonValueKind.True;
                if (duplicate != again || (again && id != _messageIds[inst]))
                    return Reply.Refused("stored-again", $"answered id {id}, duplicate {duplicate}");
                _messageIds[inst] = id;
                return Reply.Done();
            }
            case "offer":
            case "read":
            case "readWhileFull":
            {
                var args = AsMate(r.Role);
                if (r.Action == "offer") args["willAck"] = true;
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Messages, r.Action == "offer" ? _matePeer : _oldReader, "msg.recv", args)) ?? Reply.Done();
            }
            case "replyLost":
            case "oldReadersReplyLost":
            {
                var args = AsMate(null);
                if (r.Action == "replyLost") args["willAck"] = true;
                return await _daemon.OnADyingConnectionAsync(_daemon.Messages, "msg.recv", args)
                    ? Reply.Done() : Reply.Fault("the daemon did not find the connection gone");
            }
            case "readerGoes":
                _matePeer.Client.MarkReadLoopEnded();
                _daemon.Messages.CleanupClient(_matePeer.Client.Id);
                _matePeer = _daemon.NewPeer();
                return Reply.Done();
            case "lateReaderGoes":
                _matePeer.Client.MarkReadLoopEnded();
                _daemon.Messages.CleanupClient(_matePeer.Client.Id);
                // The daemon tells the lead beside this; the sweep is the same act, waited for.
                await _daemon.Messages.SweepNeverTakenOverAsync();
                return Reply.Done();
            case "acknowledgeAfterTheEnd":
            case "acknowledge":
            case "acknowledgeWhileFull":
            {
                // While the mate runs, the same msg.ack is the action "acknowledge".
                if (r.Action == "acknowledgeAfterTheEnd" && !_exited) return Reply.Unsupported("the mate has not ended");
                var args = AsMate(r.Role);
                args["ids"] = new JsonArray(_messageIds.GetValueOrDefault(inst, "m-unknown"));
                var frame = await Rpc.CallAsync(_daemon.Messages, _matePeer, "msg.ack", args);
                return Rpc.Refusal(frame) ?? (frame.GetProperty("result").GetProperty("acked").GetInt32() == 1
                    ? Reply.Done() : Reply.Refused("not-queued", "acked: 0"));
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private JsonObject AsMate(string? role) => role == "stranger"
        ? new JsonObject { ["as"] = _mate, ["callerToken"] = _tokens[_other] }
        : new JsonObject { ["callerToken"] = _tokens[_mate] };

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Disk": return Reply.Ok(_full ? "Full" : "Writable");
            case "Daemon": return Reply.Ok("Serving");
            case "Mate": return Reply.Ok(_daemon.IsLive(_mate) ? "Running" : "Exited");
        }
        if (!_messageIds.TryGetValue(instance, out var id)) return Reply.Ok(_exited ? "Unsendable" : "Absent");
        var frame = await Rpc.CallAsync(_daemon.Messages, _leadPeer, "msg.status", new JsonObject { ["ids"] = new JsonArray(id), ["callerToken"] = _tokens[_lead] });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"msg.status refused: {refused.Code}");
        var state = frame.GetProperty("result").GetProperty("messages")[0].GetProperty("state").GetString();
        var listed = 0;
        if (!_exited)
        {
            var args = AsMate(null);
            args["peek"] = true;
            var peek = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.recv", args);
            if (Rpc.Refusal(peek) is { } refusedPeek) return Reply.Fault($"msg.recv refused: {refusedPeek.Code}");
            listed = peek.GetProperty("result").GetProperty("messages").EnumerateArray()
                .Count(m => m.GetProperty("messageId").GetString() == id && m.GetProperty("text").GetString() == "statewalk " + instance);
        }
        var rows = string.Join('+', _file.Read($"SELECT state || CASE WHEN body IS NULL THEN '' ELSE ' with text' END FROM {Table} WHERE id = $v", id));
        return Reply.Ok((state, listed, rows) switch
        {
            ("queued", 1, "queued with text") => "Queued",
            ("queued", 0, "queued with text") => "Offered",
            ("read", 0, "read") => "Read",
            ("read", 0, "queued with text") => "ReadUnsaved",
            ("dropped", 0, "dropped") => "Dropped",
            var (s, n, file) => $"Other({s}, listed {n}, file: {file})",
        });
    }
}
