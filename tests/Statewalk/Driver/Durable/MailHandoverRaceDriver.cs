using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/mailbox-handover-race.kdl: the daemon that hands over and its successor, both alive, over one file
/// (<see cref="DaemonOverFiles"/>). The successor opens its stores as it starts; it has no terminals until it adopts.
///
/// Bindings: freeze = ProcessMailboxes.Freeze on the first daemon; adopt = the successor gets the terminals and
/// OnProcessesAdopted, as SessionServer.AdoptHandover does it; send / sendLate = msg.send {to: mate} to the first
/// daemon. Observed: the reply to msg.send, and msg.recv {peek: true} as the mate on the successor.
/// </summary>
sealed class MailHandoverRaceDriver : IScenarioDriver
{
    public const string Fixture = "two-daemons-one-file";

    private readonly string _lead = "sw-lead-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _mate = "sw-mate-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _leadToken;
    private readonly string _mateToken;
    private readonly DaemonOverFiles _first;
    private readonly DaemonOverFiles _second;
    /// <summary>Message → its id, or "!" and why it was not delivered.</summary>
    private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);
    private bool _adopted;

    public MailHandoverRaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        var file = new PostsFile(directory);
        _leadToken = ProcessTokens.Issue(_lead);
        _mateToken = ProcessTokens.Issue(_mate);
        _first = new DaemonOverFiles(file.Path);
        _first.Terminal(_lead, "bash");
        _first.Terminal(_mate, "claude");
        _second = new DaemonOverFiles(file.Path);
    }

    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
        ProcessTokens.Revoke(_lead);
        ProcessTokens.Revoke(_mate);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "freeze":
                _first.Messages.Mailboxes.Freeze();
                return Reply.Done();
            case "adopt":
                _second.Terminal(_lead, "bash");
                _second.Terminal(_mate, "claude");
                _second.Messages.OnProcessesAdopted();
                _adopted = true;
                return Reply.Done();
            case "send":
            case "sendLate":
            {
                var frame = await Rpc.CallAsync(_first.Messages, _first.NewPeer(), "msg.send",
                    new JsonObject { ["to"] = _mate, ["text"] = "statewalk " + r.Instance, ["callerToken"] = _leadToken });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                var result = frame.GetProperty("result");
                var delivery = result.GetProperty("results")[0];
                _answers[r.Instance!] = delivery.GetProperty("delivered").GetBoolean()
                    ? result.GetProperty("messageId").GetString()! : "!" + delivery.GetProperty("reason").GetString();
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Handover")
            return Reply.Ok(_adopted ? "Adopted" : _first.Messages.Mailboxes.IsFrozen ? "Frozen" : "Serving");
        if (!_answers.TryGetValue(instance, out var answer)) return Reply.Ok("Unsent");
        if (answer.StartsWith('!')) return Reply.Ok(answer == "!upgrading" ? "Refused" : $"Other({answer[1..]})");
        if (!_adopted) return Reply.Ok("Queued");
        var frame = await Rpc.CallAsync(_second.Messages, _second.NewPeer(), "msg.recv", new JsonObject { ["peek"] = true, ["callerToken"] = _mateToken });
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"msg.recv refused: {refused.Code}");
        return Reply.Ok(frame.GetProperty("result").GetProperty("messages").EnumerateArray().Any(m => m.GetProperty("messageId").GetString() == answer)
            ? "Carried" : "Stranded");
    }
}
