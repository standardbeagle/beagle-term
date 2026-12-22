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
internal sealed class PortForwardMessageHandler : IMessageHandler, IPortForwards, IDisposable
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
    // Serializes every transition of a connection key's watcher set and service: join, leave,
    // create, dispose, rebuild. The two maps are each thread-safe, but "last watcher left, so
    // dispose the service" spans both, and a watch that joined between the emptiness check and the
    // removal was handed a service the leaving thread then disposed — a watcher with no forwards
    // and no notifications until something recreated it.
    private readonly Lock _lifecycle = new();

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

        // A disconnected session manager stops watching. Nothing else ends a watch: the frontend
        // never sent forward:unwatch, and by the time anything could, the registry no longer
        // resolved the id to a connection — so notifications kept fanning out to manager ids
        // that no longer existed, and the last one never released its service.
        _tracker.Track(
            () => _registry.Unregistered += OnSessionUnregistered,
            () => _registry.Unregistered -= OnSessionUnregistered);
    }

    private void OnSessionUnregistered(string sessionManagerId, TransportConfig config)
        => ReleaseWatcher(sessionManagerId);

    /// <summary>
    /// Drops <paramref name="sessionManagerId"/> from every connection it watches, disposing a
    /// service nobody watches any more. Searches the watcher sets rather than asking the registry
    /// for the connection key, because the usual caller is a manager that has just left it.
    /// </summary>
    private void ReleaseWatcher(string sessionManagerId)
    {
        lock (_lifecycle)
        {
            foreach (var (key, set) in _watchers)
            {
                if (!set.TryRemove(sessionManagerId, out _) || !set.IsEmpty) continue;
                _watchers.TryRemove(key, out _);
                _orphanedOwners.TryRemove(key, out _);
                if (_services.TryRemove(key, out var svc)) svc.Dispose();
            }
        }
    }

    // A connection key whose service was let go because its connection closed, with the owner
    // to rebuild it for when the manager reconnects that key. Only keys somebody still watches.
    private readonly ConcurrentDictionary<string, string> _orphanedOwners = new();

    /// <summary>
    /// The connection under a service is gone (a deliberate disconnect, a failed host, the
    /// reconnect loop replacing it). The service used to stay in the table for as long as anyone
    /// watched the key — pinning the dead connection, holding its forwards' local listeners open
    /// on a tunnel that could carry nothing, and being handed back to the next request on that
    /// key, which then talked to a disposed connection. Now it is disposed and dropped; a reconnect
    /// rebuilds it for the same owner, and any later forward:* request rebuilds it on demand.
    /// </summary>
    private void OnServiceConnectionClosed(PortForwardService service)
    {
        lock (_lifecycle)
        {
            var key = service.ConnectionKey;
            if (!_services.TryGetValue(key, out var current) || !ReferenceEquals(current, service)) return;
            _services.TryRemove(key, out _);
            if (_watchers.TryGetValue(key, out var set) && !set.IsEmpty)
                _orphanedOwners[key] = service.SessionManagerId;
            service.Dispose();
        }
    }

    /// <summary>Services held, and keys awaiting a rebuild (diagnostics / tests).</summary>
    internal (int Services, int Orphaned, int WatchedKeys) Counts
        => (_services.Count, _orphanedOwners.Count, _watchers.Count);

    /// <summary>Test seam: start a service for <paramref name="sessionManagerId"/> over a given connection.</summary>
    internal void StartServiceForTest(string sessionManagerId, string connectionKey, WorkspaceConnection connection)
    {
        lock (_lifecycle)
        {
            AddWatcher(connectionKey, sessionManagerId);
            StartService(sessionManagerId, connectionKey, connection);
        }
    }

    /// <summary>Builds, records and starts the service for a key. Caller holds <see cref="_lifecycle"/>.</summary>
    private PortForwardService StartService(string owner, string connectionKey, WorkspaceConnection connection)
    {
        _orphanedOwners.TryRemove(connectionKey, out _);
        var svc = BuildService(owner, connectionKey, connection);
        _services[connectionKey] = svc;
        svc.Start();
        return svc;
    }

    /// <summary>
    /// On reconnect the old <see cref="WorkspaceConnection"/> (and its bridge) is dead, so rebuild
    /// the per-session services against the new connection. Re-watching re-detects current
    /// listeners; ports with an Always policy — and ports the user forwarded by hand and never
    /// stopped — auto-restart as they're re-detected.
    /// </summary>
    private void OnReconnected(object? sender, WorkspaceReconnectedEventArgs e)
    {
        lock (_lifecycle)
        {
            string owner;
            if (_services.TryRemove(e.Key, out var old))
            {
                owner = old.SessionManagerId;
                old.Dispose();
            }
            else if (!_orphanedOwners.TryRemove(e.Key, out owner!))
            {
                return;
            }
            StartService(owner, e.Key, e.NewConnection);
        }
    }

    private PortForwardService BuildService(string sessionManagerId, string connectionKey, WorkspaceConnection connection)
        => new(sessionManagerId, connectionKey, connection,
            (type, payload) => FanOut(connectionKey, sessionManagerId, type, payload), _policy,
            OnServiceConnectionClosed);

    private void FanOut(string connectionKey, string owner, string type, object? payload)
    {
        var targets = _watchers.TryGetValue(connectionKey, out var set) && !set.IsEmpty
            ? set.Keys.ToArray()
            : [owner];
        foreach (var id in targets)
            _sender.Send(type, PortForwardReplyRouting.Retarget(payload, id));
    }

    /// <summary>True when <paramref name="sessionManagerId"/> was not watching the key before.</summary>
    private bool AddWatcher(string key, string sessionManagerId)
        => _watchers.GetOrAdd(key, _ => new()).TryAdd(sessionManagerId, 0);

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("forward:watch", p => { HandleWatch(p); return Task.CompletedTask; });
        register("forward:unwatch", p => { HandleUnwatch(p); return Task.CompletedTask; });
        register("forward:start", p => HandleStart(p));
        register("forward:stop", p => { HandleStop(p); return Task.CompletedTask; });
        register("forward:list", p => { HandleList(p); return Task.CompletedTask; });
        register("forward:policy:set", p => { HandlePolicySet(p); return Task.CompletedTask; });
        register("forward:ensure", p => { HandleEnsure(p); return Task.CompletedTask; });
    }

    /// <summary>
    /// The local port at which this machine reaches <c>remotePort</c> on a session manager's host,
    /// forwarding it first when that host needs a tunnel. Asked by the window before it opens a page
    /// a program on that host requested (<c>process:urlRequested</c>): <c>localhost:5173</c> on an
    /// SSH host is nothing on this machine until it is forwarded, and may land on another local port.
    /// A host that shares this machine's localhost — the local daemon, WSL — answers with the same
    /// port and no forward. Every answer is a reply to the request (its correlation id), so the
    /// caller is never left to guess from a broadcast.
    ///
    /// <para>
    /// The forward is NOT recorded as user-started: the page asked for it once, and a restart has
    /// no reason to bring it back. A <c>never</c> policy does not stop it either — that policy is
    /// about forwarding what is DETECTED; a program opening the address is the user's work asking
    /// for it, and without the forward the page it opens cannot load.
    /// </para>
    /// </summary>
    private void HandleEnsure(JsonElement p)
    {
        var ids = RequestIds.From(p);
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        var port = JsonPayload.Int(p, "remotePort");
        if (port is not (> 0 and <= 65535))
        {
            _sender.ReplyError("forward:ensure", ids, "forward:ensure requires a 'remotePort' between 1 and 65535");
            return;
        }

        // A host link is no session, and a forward belongs to one. Saying "the same port, here" would open this
        // computer's page in place of the host's.
        if (sessionManagerId?.StartsWith(SessionTransportRegistry.HostLinkPrefix, StringComparison.Ordinal) == true
            && (!_registry.TryGetHostLink(sessionManagerId, out var link) || link.Config is WorkspaceTransportConfig))
        {
            _sender.ReplyError("forward:ensure", ids, "this window has no terminal on that host");
            return;
        }

        if (Reach(sessionManagerId, port.Value) is not { } reached)
        {
            _sender.ReplyError("forward:ensure", ids, $"Could not forward port {port.Value} from the host");
            return;
        }
        _sender.Reply("forward:ensure", ids, new Dictionary<string, object?>
        {
            ["remotePort"] = port.Value, ["localPort"] = reached.LocalPort, ["forwarded"] = reached.Forwarded,
        });
    }

    private ReachedPort? Reach(string? sessionManagerId, int remotePort)
    {
        if (string.IsNullOrEmpty(sessionManagerId) || !NeedsTunnel(sessionManagerId)) return new ReachedPort(remotePort, false, null);
        return GetOrCreateService(sessionManagerId)?.Start(remotePort) is { } f ? new ReachedPort(f.LocalPort, true, f.Own) : null;
    }

    /// <summary>
    /// <see cref="IPortForwards"/>: a host by its connection key. Null and <c>local</c> are this computer. A forward belongs to a
    /// terminal session on the host, so an SSH host this window has none on cannot be reached.
    /// </summary>
    ReachedPort? IPortForwards.Ensure(string? host, int remotePort)
    {
        if (string.IsNullOrEmpty(host) || host == TransportConfig.LocalConnectionKey) return new ReachedPort(remotePort, false, null);
        return SessionOn(host) is { } id ? Reach(id, remotePort) : null;
    }

    void IPortForwards.Stop(string? host, int remotePort, object own)
    {
        if (host is not null && SessionOn(host) is { } id && NeedsTunnel(id)) GetOrCreateService(id)?.StopOwn(remotePort, own);
    }

    private string? SessionOn(string host) => _registry.GetSessionManagerIdsForConnectionKey(host).FirstOrDefault();

    /// <summary>
    /// Whether a session manager's host is reached through a tunnel. Only SSH: WSL mirrors
    /// localhost to Windows, and the local daemon IS this machine.
    /// </summary>
    private bool NeedsTunnel(string sessionManagerId)
        => _registry.TryGet(sessionManagerId, out var config) && config is WorkspaceTransportConfig;

    private void HandleWatch(JsonElement p)
    {
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        GetOrCreateService(sessionManagerId); // creating starts it
    }

    private void HandleUnwatch(JsonElement p)
    {
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        ReleaseWatcher(sessionManagerId);
    }

    private async Task HandleStart(JsonElement p)
    {
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        var port = JsonPayload.Int(p, "remotePort");
        if (string.IsNullOrEmpty(sessionManagerId) || port is null) return;
        var svc = GetOrCreateService(sessionManagerId);
        // userInitiated: this message IS the user clicking Forward, and recording it is what
        // lets a restart re-establish the tunnel the GUI's death necessarily tore down.
        if (svc is not null) await svc.StartForwardAsync(port.Value, userInitiated: true);
    }

    private void HandleStop(JsonElement p)
    {
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        var port = JsonPayload.Int(p, "remotePort");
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
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        if (string.IsNullOrEmpty(sessionManagerId)) return;
        var svc = GetOrCreateService(sessionManagerId);
        svc?.EmitList();
    }

    private void HandlePolicySet(JsonElement p)
    {
        var sessionManagerId = JsonPayload.String(p, "sessionManagerId");
        var port = JsonPayload.Int(p, "remotePort");
        var policy = ParsePolicy(JsonPayload.String(p, "policy"));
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
        if (!NeedsTunnel(sessionManagerId) || !_registry.TryGet(sessionManagerId, out var config))
        {
            return null; // SSH-only; WSL/local are skipped.
        }

        var key = SessionTransportRegistry.GetConnectionKey(config);
        if (key is null) return null;

        lock (_lifecycle)
        {
            // Dedupe by connection: many session managers can share one SSH host.
            if (_services.TryGetValue(key, out var existing))
            {
                // A second session on a connection that is already being watched. The listeners
                // found so far were announced before it joined and will not be announced again,
                // so it is handed the current set — addressed to it alone; the sessions already
                // watching have it.
                if (AddWatcher(key, sessionManagerId))
                {
                    _sender.Send("forward:list:result",
                        PortForwardReplyRouting.Retarget(existing.Snapshot(), sessionManagerId));
                }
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
            return StartService(sessionManagerId, key, connection);
        }
    }

    private static ForwardPolicy ParsePolicy(string? s) => s switch
    {
        "always" => ForwardPolicy.Always,
        "never" => ForwardPolicy.Never,
        _ => ForwardPolicy.Ask,
    };

    public void Dispose()
    {
        _tracker.Dispose();
        lock (_lifecycle)
        {
            foreach (var svc in _services.Values)
                svc.Dispose();
            _services.Clear();
            _watchers.Clear();
            _orphanedOwners.Clear();
        }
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
