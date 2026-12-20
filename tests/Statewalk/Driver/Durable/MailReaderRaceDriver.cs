using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/mailbox-reader-gone-race.kdl: the mate's msg.recv {willAck: true, waitMs} waiting for mail on a connection that
/// ends (<see cref="DaemonOverFiles"/>).
///
/// Bindings: arrive = msg.send {to: mate}, which wakes the read: it parks at <c>mailbox.offering</c>, before the lock;
/// offer / offerNobody let it look; ends = the connection's read loop has ended (ServerClient.MarkReadLoopEnded, what
/// SessionServer does first); cleanup = MessageRpcHandler.CleanupClient. Observed: the read's reply, and msg.waiting and
/// msg.recv {peek: true} on other connections.
/// </summary>
sealed class MailReaderRaceDriver : IScenarioDriver
{
    public const string Fixture = "mate-waiting-for-mail";
    private const string Point = "mailbox.offering";
    private const string Reader = "reader";

    private readonly string _lead = "sw-lead-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _mate = "sw-mate-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _leadToken;
    private readonly string _mateToken;
    private readonly SeamControl _seams = new();
    private readonly DaemonOverFiles _daemon;
    private readonly Peer _reader;
    private Flight? _read;
    private bool _cleaned;

    public MailReaderRaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _leadToken = ProcessTokens.Issue(_lead);
        _mateToken = ProcessTokens.Issue(_mate);
        _daemon = new DaemonOverFiles(new PostsFile(directory).Path);
        _daemon.Terminal(_lead, "bash");
        _daemon.Terminal(_mate, "claude");
        _reader = _daemon.NewPeer();
    }

    public void Dispose()
    {
        _seams.Dispose();
        _daemon.Dispose();
        ProcessTokens.Revoke(_lead);
        ProcessTokens.Revoke(_mate);
    }

    public async Task<Reply?> StartAsync()
    {
        _seams.Arm(Reader, Point);
        _read = Flight.Send(Reader, _daemon.Messages, _reader, "msg.recv",
            new JsonObject { ["willAck"] = true, ["waitMs"] = 15_000, ["callerToken"] = _mateToken });
        // Its first look finds nothing; then it waits.
        if (!await _seams.UntilParkedAsync(Reader, Point) || !_seams.Go(Reader)) return Reply.Fault("the read never looked at the mailbox");
        return await _seams.SettleAsync(Reader, _read.Reply) is null && _read.Outcome is null ? null : Reply.Fault("the read is not waiting");
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "arrive":
            {
                var frame = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.send",
                    new JsonObject { ["to"] = _mate, ["text"] = "statewalk", ["callerToken"] = _leadToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                return await _seams.UntilParkedAsync(Reader, Point) ? Reply.Done() : Reply.Fault("the message did not wake the read");
            }
            case "ends":
                _reader.Client.MarkReadLoopEnded();
                return Reply.Done();
            case "cleanup":
                _daemon.Messages.CleanupClient(_reader.Client.Id);
                _cleaned = true;
                return Reply.Done();
            case "offer":
            case "offerNobody":
                if (!_seams.Go(Reader)) return Reply.Fault("the read was not parked");
                await _read!.Reply.WaitAsync(TimeSpan.FromSeconds(20));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Connection":
                return Reply.Ok(_cleaned ? "Cleaned" : _reader.Client.IsLiveHolder ? "Open" : "Ended");
            case "Read":
                if (_seams.ParkedAt(Reader) == Point) return Reply.Ok("Woken");
                return Reply.Ok(_read!.Outcome switch
                {
                    null => "Waiting",
                    "" => _read.Result!.Value.GetProperty("messages").GetArrayLength() > 0 ? "Given" : "Empty",
                    var code => $"Other({code})",
                });
        }
        var waiting = await Rpc.CallAsync(_daemon.Messages, _daemon.Window, "msg.waiting", new JsonObject { ["processId"] = _mate });
        if (Rpc.Refusal(waiting) is { } refused) return Reply.Fault($"msg.waiting refused: {refused.Code}");
        var peek = await Rpc.CallAsync(_daemon.Messages, _daemon.NewPeer(), "msg.recv", new JsonObject { ["peek"] = true, ["callerToken"] = _mateToken });
        if (Rpc.Refusal(peek) is { } refusedPeek) return Reply.Fault($"msg.recv refused: {refusedPeek.Code}");
        return Reply.Ok((waiting.GetProperty("result").GetProperty("unread").GetInt32(), peek.GetProperty("result").GetProperty("messages").GetArrayLength()) switch
        {
            (0, 0) => "Unsent",
            (1, 1) => "Unread",
            (1, 0) => "Offered",
            var (n, listed) => $"Other({n} waiting, {listed} listed)",
        });
    }
}
