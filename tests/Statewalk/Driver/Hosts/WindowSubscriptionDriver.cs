using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/window-subscription.kdl: the window's real <see cref="DaemonDesktopBackend"/>, using one host by two names. Both lead to one
/// connection until a name is moved to another. first / joins / moves = a listing by that name, as the sidebar makes it; drops = the
/// connection's own end; asks = what <c>bctl desktop split</c> sends a window.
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
    private readonly Connection _other = new();
    private readonly DaemonDesktopBackend _backend;
    private Connection _connection = new();

    public WindowSubscriptionDriver() =>
        _backend = new DaemonDesktopBackend((host, _) => Task.FromResult<ISessionBridge>(host is not null && _moved.Contains(host) ? _other : _connection),
            notify: (type, _) => _told.Enqueue(type)) { MachineName = "basehub" };

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() => _backend.Dispose();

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
                _connection = new Connection();
                gone.Drop();
                return gone.Listeners == 0 ? Reply.Done() : Reply.Fault("the window still listens to a connection that ended");
            case "asks":
                _connection.Raise("desktop.splitRequested", "{}");
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Subscription" => Reply.Ok(_connection.Listeners switch { 0 => "None", 1 => "One", _ => "Two" }),
        "Name" => Reply.Ok(!_backend.LiveHosts.Contains(Names[instance]) ? "Away" : _moved.Contains(Names[instance]) ? "Moved" : "Here"),
        "Request" => Reply.Ok(_told.Count(t => t == "desktop:splitRequested") switch { 0 => "None", 1 => "Once", _ => "Twice" }),
        _ => Reply.Fault($"no machine {machine}"),
    });

    /// <summary>A connection to a session server that has no desktops.</summary>
    private sealed class Connection : ISessionBridge
    {
        public string Host => "box";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected;
        public int Listeners => NotificationReceived?.GetInvocationList().Length ?? 0;

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default) =>
            Task.FromResult(new JsonRpcResponse(1L, Parse("""{"daemonInstanceId":"d","rev":0,"desktops":[],"ok":true}"""), null));

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Raise(string method, string json) => NotificationReceived?.Invoke(this, new WorkspaceNotificationEventArgs(method, Parse(json)));
        public void Drop() => Disconnected?.Invoke(this, new TransportDisconnectedEventArgs("cut", null));
        public void Dispose() { }
        private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
    }
}
