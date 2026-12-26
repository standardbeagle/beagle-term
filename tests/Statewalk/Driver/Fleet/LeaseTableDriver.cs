using BeagleTerm.SessionServer.Fleet;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/lease.kdl against the lease table alone (<see cref="FleetLeaseTable"/>), with no handler, token or connection: the
/// `domain` binder of tests/Statewalk/binders/lease.kdl. The `api` binder is <see cref="LeaseDriver"/>.
///
/// Bindings:
///   lease / leaseWaits         Request, by a holder of the instance's own
///   renew, release*            Renew, Release, by that holder or, for the stranger, by another
///   releaseByUser*             Release with byUser
///   holderExits (environment)  ReleaseHolder, what the handler calls when a terminal goes
///   lapse (clock)              the test clock moves on 2 min 15 s, then ExpireStale, what the handler's sweep calls
/// Observed: whether the table has the machine, its leases and, once a lease is gone, the why of its fleet.released change.
/// </summary>
sealed class LeaseTableDriver : IScenarioDriver
{
    public const string Fixture = "runner-a-e2e";
    public const string Layer = "domain";
    private const string Resource = "runner-a";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly FleetLeaseTable _table;
    private readonly Dictionary<string, string> _leaseOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _endedWhy = new(StringComparer.Ordinal);

    public LeaseTableDriver() =>
        _table = new FleetLeaseTable(_time, [new FleetResource(Resource, "e2e")])
        {
            Changed = c => { if (c.Type == "fleet.released") _endedWhy[c.Lease.Id] = c.Why; },
        };

    public void Dispose() { }

    private static FleetHolder Holder(string name) => new(FleetHolder.LocalHost, "sw-" + name, name);

    public Task<Reply> PerformAsync(Request r) => Task.FromResult(Perform(r));

    private Reply Perform(Request r)
    {
        var holder = Holder(r.Role == "stranger" ? "stranger" : r.Instance!);
        if (r.Action is "lease" or "leaseWaits")
        {
            if (r.Role != "owner") return Reply.Unsupported("the table is told who the holder is; that a caller is one, the handler proves");
            var (lease, error) = _table.Request(holder, Resource, "statewalk " + r.Instance);
            if (lease is null) return Reply.Refused(error!, null);
            _leaseOf[r.Instance!] = lease.Id;
            return Reply.Done();
        }
        if (r.Action == "lapse")
        {
            _time.Advance(TimeSpan.FromSeconds(135));
            _table.ExpireStale();
            return Reply.Done();
        }
        if (!_leaseOf.TryGetValue(r.Instance!, out var id)) return Reply.Fault($"{r.Instance} was never asked for");
        if (r.Action!.StartsWith("holderExits", StringComparison.Ordinal))
        {
            _table.ReleaseHolder(holder, "holder-exited");
            return Reply.Done();
        }
        var byUser = r.Action.StartsWith("releaseByUser", StringComparison.Ordinal);
        if (r.Role == "user" != byUser) return Reply.Unsupported($"the table has no way to {r.Action} as {r.Role}");
        var refusal = r.Action == "renew" ? _table.Renew(id, holder).Error : _table.Release(id, byUser ? null : holder, byUser).Error;
        return refusal is null ? Reply.Done() : Reply.Refused(refusal, null);
    }

    public Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Box")
            return Task.FromResult(_table.Resources.Any(r => r.Name == Resource)
                ? Reply.Ok("Listed", new() { ["held"] = _table.Leases().Count(l => l.State == "held" && l.Resource == Resource) })
                : Reply.Ok("Missing"));
        if (!_leaseOf.TryGetValue(instance, out var id)) return Task.FromResult(Reply.Ok("Absent"));
        return Task.FromResult(Reply.Ok(_table.Get(id)?.State switch
        {
            "held" => "Held",
            "queued" => "Queued",
            { } other => $"Other({other})",
            null => _endedWhy.GetValueOrDefault(id) switch
            {
                "released" => "Released",
                "released-by-user" => "ReleasedByUser",
                "holder-exited" => "HolderGone",
                "expired" => "Expired",
                var why => $"Gone({why})",
            },
        }));
    }
}
