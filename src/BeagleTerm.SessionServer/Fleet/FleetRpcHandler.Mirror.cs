using System.Text.Json;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The Fleet panel's lease rows on a daemon that aggregates the fleet but does not own the lease
/// table (the window's daemon while the inventory's hub owns it). Daemons never talk to each other, so
/// the window reads the owner's table (<c>fleet.status</c> on the daemon <c>fleet.home</c> names) and
/// hands it here as <c>fleet.leaseRows</c>. This daemon decides what to do with it: a copy is used only
/// while it does not own a table itself, only from a desktop window, and only while that window is
/// attached — a window that leaves takes its copy with it, so the panel never shows rows nobody keeps
/// current. The rows are for display: releasing one goes to the owner (<c>fleet:release</c>).
/// </summary>
internal sealed partial class FleetRpcHandler
{
    private sealed record LeaseMirror(string ClientId, IReadOnlyList<FleetResource> Resources, IReadOnlyList<FleetLeaseView> Leases, DateTimeOffset At);

    private volatile LeaseMirror? _mirror;

    /// <summary>The leases the panel shows: this daemon's own table when it owns one, else the window's copy of the owner's.</summary>
    internal IReadOnlyList<FleetLeaseView> PanelLeases() =>
        IsOwner ? _table!.Leases() : _mirror?.Leases ?? [];

    /// <summary>How long a window's copy of the owner's table is one to judge by. The window brings it again every five minutes.</summary>
    internal static readonly TimeSpan MirrorFor = TimeSpan.FromMinutes(12);

    /// <summary><see cref="PanelLeases"/>, but only as they are now: none from a copy the window has stopped renewing.</summary>
    internal IReadOnlyList<FleetLeaseView> CurrentLeases() =>
        IsOwner || _mirror is { } m && _time.GetUtcNow() - m.At <= MirrorFor ? PanelLeases() : [];

    /// <summary>The lease resources the panel shows, as <see cref="PanelLeases"/>.</summary>
    internal IReadOnlyList<FleetResource> PanelResources() =>
        IsOwner ? _table!.Resources : _mirror?.Resources ?? [];

    private void ForgetMirror(string clientId)
    {
        if (_mirror is { } m && m.ClientId == clientId) _mirror = null;
    }

    /// <summary>
    /// <c>fleet.leaseRows {hub?, hubAddress?, status: {owner, resources, leases}}</c> → <c>{used}</c>. From a desktop
    /// window only. <c>used: false</c> when this daemon owns the table (its own rows are the truth).
    /// </summary>
    private async Task HandleLeaseRows(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (!client.IsLocalWindow) { await FailAsync(client, request, "no-identity", ct); return; }
        if (IsOwner) { await client.ReplyAsync(request, new { used = false }, ct); return; }
        if (request.GetParam("status") is not { ValueKind: JsonValueKind.Object } status)
        {
            await FailAsync(client, request, "bad-request", ct);
            return;
        }
        // The owner's own terminals are "local" there: here they are the owner's machine.
        var ownerHost = Bounded(request.GetStringParam("hub")) ?? Bounded(Str(status, "owner")) ?? "home";
        var ownerAddress = Bounded(request.GetStringParam("hubAddress")) ?? ownerHost;
        _mirror = new LeaseMirror(client.Id, ParseResources(status), ParseLeases(status, ownerHost, ownerAddress), _time.GetUtcNow());
        Allocations?.MarkDirty();
        await client.ReplyAsync(request, new { used = true }, ct);
    }

    private static string? Bounded(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Length <= MaxHostChars ? s : null;

    private static List<FleetResource> ParseResources(JsonElement status)
    {
        var list = new List<FleetResource>();
        if (!status.TryGetProperty("resources", out var rs) || rs.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in rs.EnumerateArray())
        {
            if (list.Count >= FleetLeaseTable.MaxResources) break;
            if (r.ValueKind != JsonValueKind.Object) continue;
            var cap = r.TryGetProperty("capacity", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 1;
            var res = new FleetResource(Str(r, "name") ?? "", Str(r, "kind") ?? "", cap);
            if (FleetLeaseTable.Validate(res) is null) list.Add(res);
        }
        return list;
    }

    private static List<FleetLeaseView> ParseLeases(JsonElement status, string ownerHost, string ownerAddress)
    {
        var list = new List<FleetLeaseView>();
        if (!status.TryGetProperty("leases", out var ls) || ls.ValueKind != JsonValueKind.Array) return list;
        foreach (var l in ls.EnumerateArray())
        {
            if (list.Count >= FleetLeaseTable.MaxLeases) break;
            if (l.ValueKind != JsonValueKind.Object) continue;
            var id = Str(l, "id");
            var target = Str(l, "target");
            var state = Str(l, "state");
            if (string.IsNullOrEmpty(id) || id.Length > MaxIdChars || !FleetLeaseTable.IsName(target) || state is not ("held" or "queued")) continue;
            if (!l.TryGetProperty("holder", out var h) || h.ValueKind != JsonValueKind.Object) continue;
            var host = Bounded(Str(h, "host"));
            var pid = Str(h, "processId");
            if (host is null || string.IsNullOrEmpty(pid) || pid.Length > MaxIdChars) continue;
            var address = host == FleetHolder.LocalHost ? ownerAddress : host;
            if (host == FleetHolder.LocalHost) host = ownerHost;
            var resource = Str(l, "resource");
            list.Add(new FleetLeaseView(id, new FleetHolder(host, pid, EventTypes.Bound(Str(h, "name"), 128)) { Address = address }, target!,
                EventTypes.Bound(Str(l, "reason"), FleetLeaseTable.MaxReasonChars), state,
                FleetLeaseTable.IsName(resource) ? resource : null,
                FleetLeaseTable.IsName(Str(l, "kind")) ? Str(l, "kind") : null,
                Millis(l, "requestedAt") ?? DateTimeOffset.UnixEpoch, Millis(l, "grantedAt"), Millis(l, "expiresAt") ?? DateTimeOffset.UnixEpoch,
                l.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pos) ? pos : null)
            {
                Measured = l.TryGetProperty("measured", out var m) && m.ValueKind == JsonValueKind.True,
                QuietSince = Millis(l, "quietSince"),
            });
        }
        return list;
    }

    // A number field may be null (a held lease has no position, a queued one no grant time) or the wrong type: never throw on it.
    private static DateTimeOffset? Millis(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms) && ms is >= 0 and < 253402300800000
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}
