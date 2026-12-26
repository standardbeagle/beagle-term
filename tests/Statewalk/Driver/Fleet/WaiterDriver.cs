using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease-waiter-race.kdl: runner-a is held by h0; t1's lease l1 waits behind it, asked from connection c1 with
/// whileConnected (as <c>bctl fleet lease</c> asks). c1 broke: its cleanup (FleetRpcHandler.CleanupClient) runs
/// as actor c1 and parks at <c>fleet.waiter.untied</c>, inside the waiter lock; the waiter's renew from its new
/// connection c2 (waitMs 60 s, whileConnected) is r1. Ten seconds pass between the lease and the renew, so a renew
/// shows in l1's expiry. lapse moves the clock 35 s: the grace and one sweep.
///
/// Observed: l1's expiry in fleet.status terms (a full TTL from its last renew, or the grace), whether the table still
/// has it, whether r1 is answered, and — read from the handler's private tie table by reflection, the one thing the
/// wire does not show — which connection l1 is tied to.
/// </summary>
sealed class WaiterDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-held-l1-queued-on-c1";
    private const string Resource = "runner-a";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-17T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly SeamControl _seams = new();
    private readonly HashSet<string> _live = [];
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly FleetLeaseTable _table;
    private readonly FleetRpcHandler _handler;
    private readonly Peer _c1 = new();
    private readonly Peer _c2 = new();
    private string _l1 = "";
    private DateTimeOffset _renewedAt;
    private Task? _cleanup;
    private Flight? _renew;
    private bool _sentAfterExpiry;

    public WaiterDriver()
    {
        foreach (var t in new[] { "h0", "t1" })
        {
            var pid = "sw-" + t + "-" + Guid.NewGuid().ToString("N")[..8];
            _live.Add(pid);
            _tokens[t] = ProcessTokens.Issue(pid);
        }
        _table = new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e", 1)]);
        _handler = new FleetRpcHandler(_table, null, new DesktopChangeFeed(), _live.Contains, pid => "terminal", _time);
        _seams.Arm("c1", "fleet.waiter.untied");
    }

    public async Task<Reply?> StartAsync()
    {
        var held = await Rpc.CallAsync(_handler, new Peer(), "fleet.lease",
            new JsonObject { ["target"] = Resource, ["callerToken"] = _tokens["h0"] });
        if (Rpc.Refusal(held) is { } r0) return Reply.Fault("h0's lease: " + r0.Code);
        var queued = await Rpc.CallAsync(_handler, _c1, "fleet.lease",
            new JsonObject { ["target"] = Resource, ["callerToken"] = _tokens["t1"], ["ttlMs"] = 120_000, ["whileConnected"] = true });
        if (Rpc.Refusal(queued) is { } r1) return Reply.Fault("l1: " + r1.Code);
        _l1 = queued.GetProperty("result").GetProperty("lease").GetProperty("id").GetString()!;
        _time.Advance(TimeSpan.FromSeconds(10));
        return null;
    }

    public void Dispose()
    {
        _seams.Dispose();
        _handler.Dispose();
        foreach (var t in _tokens.Values) if (ProcessTokens.ProcessOf(t) is { } pid) ProcessTokens.Revoke(pid);
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "cleanupStarts" or "cleanupMisses":
                if (_cleanup is not null) return Reply.Unsupported("c1's cleanup runs once");
                _cleanup = SeamControl.Start("c1", () => { _handler.CleanupClient(_c1.Client.Id); return Task.CompletedTask; });
                await _seams.ParkedOrEndedAsync("c1", _cleanup);
                return Reply.Done();
            case "shortenAlone" or "shortenThenRenew":
                if (_cleanup is null || !_seams.Go("c1")) return Reply.Fault("c1's cleanup was not parked");
                try { await _cleanup.WaitAsync(TimeSpan.FromSeconds(20)); }
                catch (TimeoutException) { return Reply.Fault("c1's cleanup did not finish"); }
                return _renew is null ? Reply.Done() : await RenewedOrAnsweredAsync(_renew);
            case "renewSent" or "renewBlocked" or "renewTooLate":
                if (_renew is not null) return Reply.Unsupported("r1 is one renew");
                _renewedAt = _time.GetUtcNow();
                _sentAfterExpiry = _table.Get(_l1) is null;
                _renew = Flight.Send("r1", _handler, _c2, "fleet.renew", new JsonObject
                {
                    ["leaseId"] = _l1, ["callerToken"] = _tokens["t1"], ["ttlMs"] = 120_000, ["waitMs"] = 60_000, ["whileConnected"] = true,
                });
                if (r.Action != "renewBlocked") return await RenewedOrAnsweredAsync(_renew);
                await _seams.SettleAsync("r1", _renew.Reply);
                return Reply.Done();
            case "lapse":
                _time.Advance(TimeSpan.FromSeconds(35));
                if (_renew is not null) await _seams.SettleAsync("r1", _renew.Reply);
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>Waits until r1, whom nothing blocks in the model, long-polls (renewed, then tied to c2) or is answered.</summary>
    private async Task<Reply> RenewedOrAnsweredAsync(Flight renew) =>
        await Waits.UntilAsync(() => renew.Reply.IsCompleted || (Renewed && TiedTo() == _c2.Client.Id))
            ? Reply.Done() : Reply.Fault("r1 neither renewed the lease nor was answered");

    private bool Renewed => _table.Get(_l1) is { } l && l.ExpiresAt >= _renewedAt + TimeSpan.FromMinutes(2) && _renew is not null;

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        var lease = _table.Get(_l1);
        var now = _time.GetUtcNow();
        return Task.FromResult(machine switch
        {
            "Tie" => Reply.Ok(TiedTo() switch
            {
                var c when c == _c1.Client.Id => "Old",
                var c when c == _c2.Client.Id => "New",
                null => "Untied",
                var c => $"Other({c})",
            }),
            "Lease" => Reply.Ok(lease is null ? "Expired" : lease.State != "queued" ? $"Other({lease.State})"
                : lease.ExpiresAt <= now + FleetRpcHandler.WaiterGoneGrace ? "Short" : "Full"),
            "Cleanup" => Reply.Ok(_cleanup is null ? "Idle" : _seams.ParkedAt("c1") is not null ? "Holding" : _cleanup.IsCompleted ? "Done" : "Running"),
            "Renew" => Reply.Ok(_renew is null ? "Unsent"
                : _renew.Reply.IsCompleted ? _renew.Outcome == "not-found" ? _sentAfterExpiry ? "TooLate" : "Lost" : $"Answered({_renew.Outcome})"
                : Renewed ? "Polling" : "Blocked"),
            _ => Reply.Fault($"no machine {machine}"),
        });
    }

    /// <summary>The client l1 is tied to (FleetRpcHandler._waitingOn), or null.</summary>
    private string? TiedTo()
    {
        var field = typeof(FleetRpcHandler).GetField("_waitingOn", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("FleetRpcHandler._waitingOn is gone: update the waiter driver");
        var ties = (ConcurrentDictionary<string, string>)field.GetValue(_handler)!;
        return ties.TryGetValue(_l1, out var c) ? c : null;
    }
}
