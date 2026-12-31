using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/requests-before-adoption.kdl: a real hand-over between two session servers (<see cref="HandoverHost"/>), stopped where the new
/// one has the path and none of the terminals. The driver is the new one's Program. Each request goes over the wire on a connection of
/// its own to the new server: <c>list</c> is <c>operation.list</c>, <c>start</c> is a <c>session.create</c>, whose program shows whether
/// it was done. Linux only.
///
/// Bindings: adopt = <c>LiveUpgradeLaunch.CompleteAsync</c>; fail = what Program does when it cannot go on, to its end; leave = the
/// client closes its connection; askEarly and ask = the request is sent, and given time for an answer.
/// Observed: whether the new server answers <c>health</c> and has the terminal, or the old one is reached at the path again; the reply to
/// each request, or that its connection has ended without one; and the sessions started for <c>start</c>. A start that was answered
/// while the terminal was missing was AnsweredEmpty: whether it was is read at that moment.
/// </summary>
sealed class RequestsBeforeAdoptionDriver : IScenarioDriver
{
    public const string Fixture = "a-successor-that-is-bound";

    private readonly HandoverHost _host = new();
    private readonly Dictionary<string, (DaemonWireClient Client, int Id)> _asked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tooEarly = new(StringComparer.Ordinal);
    private LiveUpgradeLaunch? _launch;
    private string _terminal = "";

    public async Task<Reply?> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) return Reply.Unsupported("a terminal moves by its descriptor on Linux only");
        await _host.Old.StartAsync();
        _terminal = await _host.SpawnAsync(await _host.ConnectAsync(_host.Old), "cat", []);
        _launch = await _host.BindAsync();
        return _launch is null ? Reply.Fault($"the upgrade ended before the new server was bound: {(await _host.Outcome!).Reason}") : null;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "adopt":
            {
                await _launch!.CompleteAsync(_host.New!);
                var outcome = await _host.Outcome!.WaitAsync(HandoverHost.Bound);
                await SettledAsync();
                return outcome.Upgraded ? Reply.Done() : Reply.Refused(outcome.Stage ?? "failed", outcome.Reason);
            }
            case "fail":
            {
                var outcome = await _host.FailAsync();
                await SettledAsync();
                return outcome.Upgraded ? Reply.Refused("moved", "the old server let go of its terminals") : Reply.Done();
            }
            case "askEarly" or "ask":
            {
                var client = await _host.ConnectAsync(_host.New!);
                var id = r.Instance == "start" ? client.Send("session.create", new { command = "cat", cwd = "/", cols = 80, rows = 24 })
                    : client.Send("operation.list", new { });
                _asked[r.Instance!] = (client, id);
                var bound = r.Action == "ask" ? HandoverHost.Answer : SeamControl.Settle;
                try { await client.AwaitReplyAsync(id, bound); }
                catch (Exception ex) when (ex is IOException or TimeoutException) { /* what is observed then says so */ }
                if (client.TryFindReply(id) is not null && !HandoverHost.Has(_host.New, _terminal)) _tooEarly.Add(r.Instance!);
                return Reply.Done();
            }
            case "leave":
            {
                var client = _asked[r.Instance!].Client;
                client.HangUp();
                try { await client.Served!.WaitAsync(HandoverHost.Answer); }
                catch (TimeoutException) { return Reply.Refused("not-noticed", "the new server still serves a connection that has ended"); }
                return Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>It is decided who serves: every request that waited has its answer, or its connection has ended. One that has neither is seen waiting.</summary>
    private async Task SettledAsync()
    {
        foreach (var (client, id) in _asked.Values)
            try { await client.AwaitReplyAsync(id, HandoverHost.Answer); }
            catch (TimeoutException) { }
            catch (IOException)
            {
                // The client reads the end of its connection a moment before the server is done with it, and the latter is what is observed.
                try { await client.Served!.WaitAsync(HandoverHost.Answer); }
                catch (TimeoutException) { }
            }
    }

    private static int Sessions(Daemon server) => server.HandlerForTests<SessionRpcHandler>().HandoverCandidates().Count;

    public async Task<Reply> ObserveAsync(string machine, string instance) => Reply.Ok(machine == "Successor" ? await SuccessorAsync() : RequestNow(instance));

    private async Task<string> SuccessorAsync()
    {
        var (atNew, atOld) = (await _host.New!.AnswersHereAsync(CancellationToken.None) is true, await _host.Old.AnswersHereAsync(CancellationToken.None) is true);
        return (atNew, atOld, HandoverHost.Has(_host.New, _terminal), HandoverHost.Has(_host.Old, _terminal)) switch
        {
            (true, false, false, true) => "Bound",
            (true, false, true, false) => "Serving",
            (false, true, false, true) => "Failed",
            var (n, o, nt, ot) => $"Mixed(at the path: new {n}, old {o}; has the terminal: new {nt}, old {ot})",
        };
    }

    private string RequestNow(string request)
    {
        if (!_asked.TryGetValue(request, out var asked)) return "Unsent";
        var started = Sessions(_host.New!) + Sessions(_host.Old);
        if (asked.Client.TryFindReply(asked.Id) is not { } reply)
        {
            if (request == "start" && started > 0) return "DoneUnanswered";
            return asked.Client.Served!.IsCompleted ? "Dropped" : "Waiting";
        }
        if (HandoverHost.Reason(reply) is { } no) return $"Refused({no})";
        if (_tooEarly.Contains(request)) return "AnsweredEmpty";
        if (request == "start") return started == 1 ? "Answered" : $"Started({started})";
        return reply.GetProperty("result").GetRawText().Contains(_terminal, StringComparison.Ordinal) ? "Answered" : "AnsweredEmpty";
    }

    public void Dispose() => _host.Dispose();
}
