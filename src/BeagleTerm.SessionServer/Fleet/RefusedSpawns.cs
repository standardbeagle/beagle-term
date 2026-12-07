using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The spawns whose wait for an agent slot ended without starting (cancelled by the user, force-
/// cancelled from the window or by its agent, expired, the hold ended under it), kept so the window's
/// "Start again" re-runs EXACTLY what was asked — command, arguments, directory, BEAGLE_ environment,
/// secrets by name, template, name, tags — through the ordinary <c>process.spawn</c> path
/// (<c>respawnOf</c>), where it waits for a slot again like any spawn. The daemon's record of the
/// request is the source of truth; the window holds only the opaque id.
/// <para>
/// What is kept is the request's own parameters minus what belongs to one request and one caller:
/// its correlation id, its geometry, and its caller token (the respawn is judged as ITS caller, so
/// a parent link or an identity is never replayed). Secrets are names; their values are resolved
/// again at the respawn, from this host's leases. Bounded (<see cref="Max"/> records,
/// <see cref="Ttl"/>), in memory: a daemon restart forgets them, and "Start again" then says so.
/// A record is taken by the client it was refused to (the GUI's bridge survives a page reload), once.
/// </para>
/// </summary>
internal sealed class RefusedSpawns
{
    internal const int Max = 64;
    internal static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    /// <summary>Request parameters that belong to one request or one caller, never to the record.</summary>
    internal static readonly string[] PerRequest =
        ["correlationId", "cols", "rows", "cellWidth", "cellHeight", "callerToken", "respawnOf", "window", "autoContinue", "continueOf"];

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, (string ClientId, JsonObject Params, DateTimeOffset At)> _records = new(StringComparer.Ordinal);

    public RefusedSpawns(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public int Count
    {
        get { lock (_gate) return _records.Count; }
    }

    /// <summary>Records a refused spawn's request; returns the id the refusal names.</summary>
    public string? Remember(string clientId, JsonElement? requestParams)
    {
        if (requestParams is not { ValueKind: JsonValueKind.Object } p) return null;
        if (JsonNode.Parse(p.GetRawText()) is not JsonObject kept) return null;
        foreach (var name in PerRequest) kept.Remove(name);
        var id = "rs-" + Guid.NewGuid().ToString("N");
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var stale in _records.Where(r => now - r.Value.At > Ttl).Select(r => r.Key).ToList()) _records.Remove(stale);
            while (_records.Count >= Max) _records.Remove(_records.MinBy(r => r.Value.At).Key);
            _records[id] = (clientId, kept, now);
        }
        return id;
    }

    /// <summary>
    /// The spawn request a respawn stands for: the recorded parameters, with the respawn's own
    /// per-request ones (correlation id, geometry, caller token) and its session manager. Null when
    /// there is no such record for this client (never made, taken, aged out, the daemon restarted).
    /// </summary>
    public JsonElement? Take(string id, string clientId, JsonElement? respawnParams)
    {
        JsonObject recorded;
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var r) || r.ClientId != clientId || _time.GetUtcNow() - r.At > Ttl) return null;
            _records.Remove(id);
            recorded = r.Params;
        }
        if (respawnParams is { ValueKind: JsonValueKind.Object } now)
            foreach (var prop in now.EnumerateObject())
                if (Array.IndexOf(PerRequest, prop.Name) >= 0 && prop.Name != "respawnOf" || prop.Name == "sessionManagerId")
                    recorded[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
        return JsonSerializer.SerializeToElement(recorded);
    }
}
