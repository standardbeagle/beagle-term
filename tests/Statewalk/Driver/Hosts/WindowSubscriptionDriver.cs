using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/window-subscription.kdl: the window's real <see cref="DaemonDesktopBackend"/>, using one host by two names. Both lead to one
/// connection until a name is moved to another. first / joins / moves = a listing by that name, as the sidebar makes it; drops = the
/// connection's own end; connects = the host's manager announcing a connection; asks = what <c>bctl desktop split</c> sends a window.
///
/// What the page shows goes through the window's own host links, routes and notification forwarding. This is the page: told of a link, it
/// lists that host's posts, and it shows a post it is sent only with an id it can place. posted / missed = the daemon's side of
/// <c>bctl notice post</c>. A tab is a session manager of this window on the host.
/// </summary>
sealed class WindowSubscriptionDriver : IScenarioDriver
{
    public const string Fixture = "window-subscription";
    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["plain"] = "workspace://me@box",
        ["port"] = "workspace://me@box:22",
    };

    private readonly ConcurrentQueue<string> _told = new();
    private readonly HashSet<string> _moved = new(StringComparer.Ordinal);
    private readonly Connection _other = new(null);
    private readonly DaemonDesktopBackend _backend;
    private readonly SessionTransportRegistry _registry = new();
    private readonly BridgeNotificationRouter _forwarding;
    private readonly Page _page = new();
    private readonly Host _host = new();
    private Connection _connection;

    public WindowSubscriptionDriver()
    {
        _connection = new Connection(_host);
        var sender = new MessageSender(_page, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        _forwarding = new BridgeNotificationRouter(sender, new Dictionary<string, string> { ["post.changed"] = "post:changed" },
            hostWideMethods: new HashSet<string> { "post.changed" }, registry: _registry);
        var links = new HostLinks(_registry, sender, _forwarding.WireHost);
        // This computer's manager is never asked: a request of the host's own link that falls through to it is a fault.
        var pipeline = new BridgeRequestPipeline(new SessionManagerBridgeResolver(new NoLocalDaemon(), null, _registry), _forwarding.WireIfNeeded, "statewalk");
        new ProjectMessageHandler(sender, pipeline, () => null).Register((type, handler) => _page.Handlers[type] = handler);
        _backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is not null && _moved.Contains(host) ? _other : _connection),
            notify: (type, _) => _told.Enqueue(type)) { MachineName = "basehub", Links = links };
        _backend.Follow([_host]);
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose()
    {
        _backend.Dispose();
        _forwarding.Dispose();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "first" or "joins":
                await _backend.GetLayoutAsync(Names[r.Instance!]);
                return Reply.Done();
            case "moves" or "movesLast":
                _moved.Add(Names[r.Instance!]);
                await _backend.GetLayoutAsync(Names[r.Instance!]);
                return Reply.Done();
            case "drops":
                var gone = _connection;
                _connection = new Connection(_host);
                _host.Up = null;
                gone.Drop();
                return gone.WindowListeners == 0 ? Reply.Done() : Reply.Fault("the window still listens to a connection that ended");
            case "connects":
                _host.Announce(TransportConfig.Parse(Names[r.Instance!])!, _connection);
                return Reply.Done();
            case "opens":
                _registry.Register(TabManager, TransportConfig.Parse(Names["plain"])!);
                _forwarding.WireIfNeeded(_connection, TabManager);
                return Reply.Done();
            case "closes":
                _registry.Unregister(TabManager);
                return Reply.Done();
            case "posted" or "missed":
                _host.Asked = true;
                if (_connection.Subscribed) _connection.Raise("post.changed", $$"""{"post":{{Question}}}""");
                return _page.Copies > 1 ? Reply.Fault("the page was told of one question twice") : Reply.Done();
            case "asks":
                _connection.Raise("desktop.splitRequested", "{}");
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Subscription" => Reply.Ok(_connection.WindowListeners switch { 0 => "None", 1 => "One", _ => "Two" }),
        "Name" => Reply.Ok(!_backend.LiveHosts.Contains(Names[instance]) ? "Away" : _moved.Contains(Names[instance]) ? "Moved" : "Here"),
        "Request" => Reply.Ok(_told.Count(t => t == "desktop:splitRequested") switch { 0 => "None", 1 => "Once", _ => "Twice" }),
        "Tab" => Reply.Ok(_registry.TryGet(TabManager, out _) ? "Open" : "Closed"),
        "Question" => Reply.Ok(_page.Shows ? "Heard" : _host.Asked ? "Waiting" : "None"),
        _ => Reply.Fault($"no machine {machine}"),
    });

    private const string TabManager = "sm-tab";
    private const string Question = """{"id":"q1","title":"Deploy now?"}""";

    /// <summary>The host: what it keeps, and the window's manager of connections to it.</summary>
    private sealed class Host : ISessionBridgeManager
    {
        public bool Asked;
        public ISessionBridge? Up;
        public event EventHandler<SessionBridgeConnectedEventArgs>? BridgeConnected;
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
        public void Announce(TransportConfig config, ISessionBridge bridge)
        {
            Up = bridge;
            BridgeConnected?.Invoke(this, new SessionBridgeConnectedEventArgs(config, bridge));
        }
        public ISessionBridge? TryGetConnectedBridge(TransportConfig config) => Up;
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
            throw new InvalidOperationException("nothing here connects a host");
        public void RemoveBridge(TransportConfig config) { }
    }

    private sealed class NoLocalDaemon : ISessionBridgeManager
    {
        public event EventHandler<SessionBridgeReconnectedEventArgs>? BridgeReconnected { add { } remove { } }
        public event EventHandler<SessionBridgeReconnectFailedEventArgs>? BridgeReconnectFailed { add { } remove { } }
        public Task<ISessionBridge> GetOrCreateBridgeAsync(TransportConfig config, CancellationToken ct = default, IProgress<ConnectionProgress>? progress = null) =>
            throw new InvalidOperationException("a host's request went to this computer");
        public void RemoveBridge(TransportConfig config) { }
    }

    /// <summary>The page: it lists a host's posts when it is linked to it, and shows what it is told under an id it knows.</summary>
    private sealed class Page : IMessageTransport
    {
        public readonly Dictionary<string, Func<JsonElement, Task>> Handlers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _linked = new(StringComparer.Ordinal);
        public bool Shows { get; private set; }
        public int Copies { get; private set; }
        public event Action<string>? MessageReceived { add { } remove { } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;

        public void Send(string message)
        {
            using var doc = JsonDocument.Parse(message);
            var payload = doc.RootElement.GetProperty("payload");
            string? Id(string name) => payload.TryGetProperty(name, out var v) ? v.GetString() : null;
            switch (doc.RootElement.GetProperty("type").GetString())
            {
                case "host:linked":
                    _linked.Add(Id("sessionManagerId")!);
                    _ = Handlers["post:list"](JsonSerializer.SerializeToElement(new { sessionId = Id("sessionManagerId"), correlationId = "c" }));
                    break;
                case "host:unlinked":
                    _linked.Remove(Id("sessionManagerId")!);
                    break;
                case "post:list:result" when _linked.Contains(Id("sessionManagerId")!):
                    Shows |= payload.GetProperty("posts").GetArrayLength() > 0;
                    break;
                case "post:changed" when Id("sessionId") is { } id && _linked.Contains(id):
                    Shows = true;
                    Copies++;
                    break;
            }
        }
    }

    /// <summary>A connection to a session server that has no desktops, and the one question its host asked.</summary>
    private sealed class Connection(Host? host) : ISessionBridge
    {
        /// <summary>The page asked this connection for the host's posts, which subscribes it to them.</summary>
        public bool Subscribed { get; private set; }
        public string Host => "box";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        /// <summary>The window's own listeners; the forwarding to the page is not one.</summary>
        public int WindowListeners => NotificationReceived?.GetInvocationList().Count(d => d.Method.DeclaringType?.DeclaringType != typeof(BridgeNotificationRouter)) ?? 0;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            if (method == "post.list") Subscribed = true;
            var posts = host is { Asked: true } ? $"[{Question}]" : "[]";
            return Task.FromResult(new JsonRpcResponse(1L, Parse($$"""{"daemonInstanceId":"d","rev":0,"desktops":[],"posts":{{posts}},"ok":true}"""), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Raise(string method, string json) => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, Parse(json)));
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("cut", null));
        public void Dispose() { }
        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    }
}
