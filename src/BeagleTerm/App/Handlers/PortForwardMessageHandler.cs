using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Frontend-facing handler for auto SSH port forwarding (forward:* messages). Owns one
/// <see cref="PortForwardService"/> per sessionManagerId and resolves the underlying
/// <see cref="WorkspaceConnection"/> via the shared <see cref="SessionTransportRegistry"/>.
///
/// SSH-only by design: WSL already mirrors localhost to Windows, so only
/// <see cref="WorkspaceTransportConfig"/> connections are wired.
/// </summary>
internal sealed class PortForwardMessageHandler : IMessageHandler, IDisposable
{
    private readonly MessageSender _sender;
    private readonly SessionTransportRegistry _registry;
    private readonly WorkspaceConnectionManager _connections;
    private readonly IForwardPolicyStore _policy;
    // Keyed by connection key (not sessionManagerId): forwarding is per-SSH-connection, so
    // multiple session managers sharing one host get a single service / one prompt per port.
    private readonly ConcurrentDictionary<string, PortForwardService> _services = new();
    // Every session manager watching a connection key. A service is shared per key, so its replies
    // fan out to all of them (each retargeted to that manager's id) instead of going only to
    // whichever desktop happened to create the service first.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _watchers = new();
    private readonly EventSubscriptionTracker _tracker = new();

    public PortForwardMessageHandler(
        MessageSender sender,
        SessionTransportRegistry registry,
        WorkspaceConnectionManager connections,
        IForwardPolicyStore policy)
    {
        _sender = sender;
        _registry = registry;
        _connections = connections;
        _policy = policy;

        // WorkspaceConnectionManager.Default is a long-lived singleton; track the subscription so
        // Dispose() (on GUI reconnect → new MessageRouter) detaches it (event-subscription rule).
        _tracker.Track(
            () => _connections.Reconnected += OnReconnected,
            () => _connections.Reconnected -= OnReconnected);
    }

    /// <summary>
    /// On reconnect the old <see cref="WorkspaceConnection"/> (and its bridge) is dead, so rebuild
    /// the per-session services against the new connection. Re-watching re-detects current
    /// listeners; ports with an Always policy — and ports the user forwarded by hand and never
    /// stopped — auto-restart as they're re-detected.
    /// </summary>
    private void OnReconnected(object? sender, WorkspaceReconnectedEventArgs e)
    {
        if (!_services.TryRemove(e.Key, out var old)) return;
        var owner = old.SessionManagerId;
        old.Dispose();
        var svc = BuildService(owner, e.Key, e.NewConnection);
        if (_services.TryAdd(e.Key, svc)) svc.Start();
        else svc.Dispose();
    }

    private PortForwardService BuildService(string sessionManagerId, string connectionKey, WorkspaceConnection connection)
        => new(sessionManagerId, connectionKey, connection,
            (type, payload) => FanOut(connectionKey, sessionManagerId, type, payload), _policy);

    private void FanOut(string connectionKey, string owner, string type, object? payload)
    {
        var targets = _watchers.TryGetValue(connectionKey, out var set) && !set.IsEmpty
            ? set.Keys.ToArray()
            : [owner];
        foreach (var id in targets)
            _sender.Send(type, PortForwardReplyRouting.Retarget(payload, id));
    }

    private void AddWatcher(string key, string sessionManagerId)
        => _watchers.GetOrAdd(key, _ => new()).TryAdd(sessionManagerId, 0);

    /// <summary>Removes one watcher; <paramref name="wasLast"/> is true when none remain.</summary>
    private bool RemoveWatcher(string key, string sessionManagerId, out bool wasLast)
    {
        wasLast = true;
        if (!_watchers.TryGetValue(key, out var set)) return true;
        set.TryRemove(sessionManagerId, out _);
        wasLast = set.IsEmpty;
        if (wasLast) _watchers.TryRemove(key, out _);
        return true;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("forward:watch", p => { HandleWatch(p); return Task.CompletedTask; });
        register("forward:unwatch", p => { HandleUnwatch(p); return Task.CompletedTask; });
        register("forward:start", p => HandleStart(p));
        register("forward:stop", p => { HandleStop(p); return Task.CompletedTask; });
        register("forward:list", p => { HandleList(p); return Task.CompletedTask; });
        register("forward:policy:set", p => { HandlePolicySet(p); return Task.CompletedTask; });
    }

    private void HandleWatch(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        GetOrCreateService(sessionManagerId); // creating starts it
    }

    private void HandleUnwatch(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        if (_registry.TryGet(sessionManagerId, out var config) &&
            config is WorkspaceTransportConfig &&
            SessionTransportRegistry.GetConnectionKey(config) is { } key &&
            RemoveWatcher(key, sessionManagerId, out var wasLast) && wasLast &&
            _services.TryRemove(key, out var svc))
        {
            svc.Dispose();
        }
    }

    private async Task HandleStart(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        var port = GetInt(p, "remotePort");
        if (string.IsNullOrEmpty(sessionManagerId) || port is null) return;
        var svc = GetOrCreateService(sessionManagerId);
        // userInitiated: this message IS the user clicking Forward, and recording it is what
        // lets a restart re-establish the tunnel the GUI's death necessarily tore down.
        if (svc is not null) await svc.StartForwardAsync(port.Value, userInitiated: true);
    }

    private void HandleStop(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        var port = GetInt(p, "remotePort");
        if (string.IsNullOrEmpty(sessionManagerId) || port is null) return;
        // Resolve through the same path as every other message: _services is keyed by
        // CONNECTION KEY, so the old sessionManagerId lookup never found the service and
        // forward:stop silently did nothing — the forward could only be ended by policy:set
        // Never or by closing the app.
        var svc = GetOrCreateService(sessionManagerId);
        svc?.StopForward(port.Value, userInitiated: true);
    }

    private void HandleList(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        var svc = GetOrCreateService(sessionManagerId);
        svc?.EmitList();
    }

    private void HandlePolicySet(JsonElement p)
    {
        var sessionManagerId = GetString(p, "sessionManagerId");
        var port = GetInt(p, "remotePort");
        var policy = ParsePolicy(GetString(p, "policy"));
        if (string.IsNullOrEmpty(sessionManagerId) || port is null) return;
        var svc = GetOrCreateService(sessionManagerId);
        svc?.SetPolicy(port.Value, policy);
    }

    /// <summary>
    /// Resolves (and lazily creates+starts) the service for a session manager. Returns null
    /// when the session manager isn't an SSH workspace connection or isn't connected yet.
    /// </summary>
    private PortForwardService? GetOrCreateService(string sessionManagerId)
    {
        if (!_registry.TryGet(sessionManagerId, out var config) ||
            config is not WorkspaceTransportConfig)
        {
            return null; // SSH-only; WSL/local are skipped.
        }

        var key = SessionTransportRegistry.GetConnectionKey(config);
        if (key is null) return null;

        // Dedupe by connection: many session managers can share one SSH host.
        if (_services.TryGetValue(key, out var existing))
        {
            AddWatcher(key, sessionManagerId);
            return existing;
        }

        if (!_connections.TryGetConnection(key, out var connection))
        {
            _sender.Send("forward:error", new
            {
                sessionManagerId,
                error = "connection not ready for port forwarding",
            });
            return null;
        }

        AddWatcher(key, sessionManagerId);
        var svc = BuildService(sessionManagerId, key, connection);

        if (!_services.TryAdd(key, svc))
        {
            // Never started, so disposing it sends no net.unwatch (which would unwatch the
            // winner's identical bridge-level watch).
            svc.Dispose();
            return _services.TryGetValue(key, out var winner) ? winner : null;
        }

        svc.Start();
        return svc;
    }

    private static string? GetString(JsonElement p, string name)
        => p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? GetInt(JsonElement p, string name)
        => p.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;

    private static ForwardPolicy ParsePolicy(string? s) => s switch
    {
        "always" => ForwardPolicy.Always,
        "never" => ForwardPolicy.Never,
        _ => ForwardPolicy.Ask,
    };

    public void Dispose()
    {
        _tracker.Dispose();
        foreach (var svc in _services.Values)
            svc.Dispose();
        _services.Clear();
        _watchers.Clear();
    }
}

/// <summary>Reply routing for services shared by several session managers.</summary>
internal static class PortForwardReplyRouting
{
    /// <summary>
    /// Copy of <paramref name="payload"/> with <c>sessionManagerId</c> set to
    /// <paramref name="sessionManagerId"/>, so a shared service's reply reaches each watcher
    /// under that watcher's own id.
    /// </summary>
    public static object Retarget(object? payload, string sessionManagerId)
    {
        var node = payload is null
            ? new System.Text.Json.Nodes.JsonObject()
            : System.Text.Json.JsonSerializer.SerializeToNode(payload) as System.Text.Json.Nodes.JsonObject
              ?? new System.Text.Json.Nodes.JsonObject();
        node["sessionManagerId"] = sessionManagerId;
        return node;
    }
}
