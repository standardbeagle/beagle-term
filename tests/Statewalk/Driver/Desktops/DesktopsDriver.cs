using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/desktops.kdl against a daemon's desktops: a DesktopRpcHandler over a LayoutService built as the daemon
/// builds it (keepsAWindowTab: false) on a desktops.db in a temp directory, never the user's.
///
/// Bindings:
///   create                       desktop.create {id, name}: each creation of an instance gets a fresh id
///   close                        desktop.detach {id}
///   closeLastNamingReplacement   desktop.detach {id, replacementId, replacementName}: the replacement is the
///                                other instance, under a fresh id
///   reattach                     desktop.reattach {id}; {reattached: false} is refused already-attached when
///                                known, unknown when not
///   shutdown                     desktop.shutdown {id}
/// An instance never created is addressed by an id nothing made. Observed: desktop.list (each row and its
/// detachedAt; the number of rows).
/// </summary>
sealed class DesktopsDriver : IScenarioDriver
{
    public const string Fixture = "daemon-no-desktops";

    private readonly string _dir;
    private readonly SessionStore _store;
    private readonly DesktopRpcHandler _handler;
    private readonly Peer _user = new();
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];
    private int _generation;

    public DesktopsDriver(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        _store = new SessionStore(Path.Combine(dir, "desktops.db"));
        _handler = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The id an instance goes by now; one nothing made until it is created.</summary>
    private string IdOf(string instance) => _ids.TryGetValue(instance, out var id) ? id : $"sw-{instance}-never-{_tag}";

    private string Fresh(string instance) => _ids[instance] = $"sw-{instance}-{++_generation}-{_tag}";

    public async Task<Reply> PerformAsync(Request r)
    {
        var inst = r.Instance!;
        switch (r.Action)
        {
            case "create":
            {
                var id = Fresh(inst);
                var frame = await Rpc.CallAsync(_handler, _user, "desktop.create", new JsonObject { ["id"] = id, ["name"] = "statewalk " + inst });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "close":
            {
                var frame = await Rpc.CallAsync(_handler, _user, "desktop.detach", new JsonObject { ["id"] = IdOf(inst) });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "closeLastNamingReplacement":
            {
                var other = inst == "d1" ? "d2" : "d1";
                var args = new JsonObject { ["id"] = IdOf(inst) };
                var replacement = Fresh(other);
                args["replacementId"] = replacement;
                args["replacementName"] = "statewalk " + other;
                var frame = await Rpc.CallAsync(_handler, _user, "desktop.detach", args);
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
            case "reattach":
            {
                var frame = await Rpc.CallAsync(_handler, _user, "desktop.reattach", new JsonObject { ["id"] = IdOf(inst) });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                var result = frame.GetProperty("result");
                if (result.GetProperty("reattached").GetBoolean()) return Reply.Done();
                return result.GetProperty("known").GetBoolean()
                    ? Reply.Refused("already-attached", "reattached false, known true")
                    : Reply.Refused("unknown", "known false");
            }
            case "shutdown":
            {
                var frame = await Rpc.CallAsync(_handler, _user, "desktop.shutdown", new JsonObject { ["id"] = IdOf(inst) });
                return Rpc.Refusal(frame) ?? Reply.Done();
            }
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var frame = await Rpc.CallAsync(_handler, _user, "desktop.list", new JsonObject());
        if (Rpc.Refusal(frame) is { } refused) return Reply.Fault($"desktop.list refused: {refused.Code}");
        var rows = frame.GetProperty("result").GetProperty("desktops").EnumerateArray().ToList();
        if (machine == "Host") return Reply.Ok("Up", new() { ["rows"] = rows.Count });
        if (!_ids.TryGetValue(instance, out var id)) return Reply.Ok(rows.Any(d => d.GetProperty("id").GetString() == IdOf(instance)) ? "Other(listed)" : "Absent");
        var row = rows.FirstOrDefault(d => d.GetProperty("id").GetString() == id);
        if (row.ValueKind == JsonValueKind.Undefined) return Reply.Ok("Gone");
        var detached = row.TryGetProperty("detachedAt", out var at) && at.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        return Reply.Ok(detached ? "Detached" : "Attached");
    }
}
